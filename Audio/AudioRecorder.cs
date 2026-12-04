using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MeetingMinutesAssistant;

internal sealed record AudioDeviceOption(string Label, string? Id);

internal sealed class AudioRecorder
{
    public const string DefaultDeviceLabel = "Windows 默认设备";
    private const int DeviceNotFound = unchecked((int)0x80070490);
    private const int DeviceInvalidated = unchecked((int)0x88890004);
    private readonly Lane _playback;
    private readonly Lane _microphone;
    private Timer? _flushTimer;
    private long _origin;
    private long _origin100Ns;
    private int _stopping;

    public AudioRecorder(string? playbackId, string? microphoneId, Action<AudioClip> publish)
    {
        using var devices = new MMDeviceEnumerator();
        _playback = CreateLane(devices, playbackId, AudioTrack.Playback, publish);
        try
        {
            _microphone = CreateLane(devices, microphoneId, AudioTrack.Microphone, publish);
        }
        catch
        {
            _playback.Recorder.Dispose();
            _playback.Device.Dispose();
            throw;
        }
    }

    public event Action<string>? Faulted;
    public long ElapsedMs => _origin == 0 ? 0 : (long)Stopwatch.GetElapsedTime(_origin).TotalMilliseconds;
    public double PlaybackLevel => _playback.Segmenter.Level(ElapsedMs);
    public double MicrophoneLevel => _microphone.Segmenter.Level(ElapsedMs);
    public AudioDeviceOption PlaybackDevice => _playback.Option;
    public AudioDeviceOption MicrophoneDevice => _microphone.Option;

    public static (string Playback, string Microphone) DefaultDeviceNames()
    {
        using var devices = new MMDeviceEnumerator();
        return (DefaultDeviceName(devices, DataFlow.Render), DefaultDeviceName(devices, DataFlow.Capture));
    }

    public static AudioDeviceOption[] ListDevices(DataFlow flow)
    {
        using var devices = new MMDeviceEnumerator();
        var options = new List<AudioDeviceOption> { new(DefaultDeviceLabel, null) };
        foreach (var device in devices.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
                options.Add(new AudioDeviceOption(DeviceName(device), device.ID));
        }

        return options.ToArray();
    }

    public void Start()
    {
        _origin = Stopwatch.GetTimestamp();
        _origin100Ns = (long)(_origin * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));
        StartLane(_playback);
        StartLane(_microphone);
        _flushTimer = new Timer(_ =>
        {
            var now = ElapsedMs;
            _playback.Segmenter.FlushQuiet(now);
            _microphone.Segmenter.FlushQuiet(now);
        }, null, 160, 160);
    }

    public async Task StopAsync()
    {
        Interlocked.Exchange(ref _stopping, 1);
        _playback.Recorder.StopRecording();
        _microphone.Recorder.StopRecording();
        if (_flushTimer is not null)
            await _flushTimer.DisposeAsync();

        await Task.WhenAll(_playback.Recorder.DisposeAsync().AsTask(), _microphone.Recorder.DisposeAsync().AsTask());
        _playback.Device.Dispose();
        _microphone.Device.Dispose();
        _playback.Segmenter.Finish();
        _microphone.Segmenter.Finish();
    }

    private Lane CreateLane(MMDeviceEnumerator devices, string? id, AudioTrack track, Action<AudioClip> publish)
    {
        var playback = track == AudioTrack.Playback;
        var label = playback ? "电脑播放" : "麦克风";
        MMDevice? device = null;
        try
        {
            var flow = playback ? DataFlow.Render : DataFlow.Capture;
            var selected = id is null ? null : FindActiveDevice(devices, id);
            device = selected ?? devices.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            var option = new AudioDeviceOption(DeviceName(device), selected is not null ? id : null);
            var builder = new WasapiRecorderBuilder().WithDevice(device).WithBufferLength(80)
                .WithFormat(new WaveFormat(PcmSegmenter.SampleRate, 16, playback ? 2 : 1));
            if (playback)
                builder.WithLoopbackCapture();

            var recorder = builder.Build();
            var segmenter = new PcmSegmenter(track, publish);
            recorder.DataAvailable += (data, flags, _, qpc) =>
            {
                var now = ElapsedMs;
                var start = (qpc - _origin100Ns) / TimeSpan.TicksPerMillisecond;
                if (qpc <= 0 || start < -100 || start > now + 100 || (flags & AudioClientBufferFlags.TimestampError) != 0)
                    start = now - data.Length / recorder.WaveFormat.BlockAlign * 1000L / PcmSegmenter.SampleRate;
                segmenter.Push(data, playback, Math.Max(0, start));
            };
            recorder.RecordingStopped += (_, args) =>
            {
                if (Volatile.Read(ref _stopping) == 0)
                    Faulted?.Invoke(AudioError(label, "录音中断", args.Exception));
            };

            return new Lane(label, option, device, recorder, segmenter);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            device?.Dispose();
            throw new InvalidOperationException(AudioError(label, "设备无法打开", error), error);
        }
    }

    private static string DefaultDeviceName(MMDeviceEnumerator devices, DataFlow flow)
    {
        if (!devices.TryGetDefaultAudioEndpoint(flow, Role.Multimedia, out var device))
            return "未找到默认设备";
        using (device)
            return DeviceName(device);
    }

    private static string DeviceName(MMDevice device)
    {
        try { return device.FriendlyName; }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            return "未命名音频设备";
        }
    }

    private static MMDevice? FindActiveDevice(MMDeviceEnumerator devices, string id)
    {
        MMDevice? device = null;
        var active = false;
        try
        {
            device = devices.GetDevice(id);
            active = device.State == DeviceState.Active;
            return active ? device : null;
        }
        catch (COMException error) when (error.HResult is DeviceNotFound or DeviceInvalidated)
        {
            return null;
        }
        finally
        {
            if (!active)
                device?.Dispose();
        }
    }

    private static void StartLane(Lane lane)
    {
        try { lane.Recorder.StartRecording(); }
        catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(AudioError(lane.Label, "录音无法启动", error), error);
        }
    }

    private static string AudioError(string label, string problem, Exception? error)
    {
        var code = error is null ? "" : $"（0x{error.HResult:X8}）";
        var guide = label == "麦克风"
            ? "请检查设备连接和 Windows 麦克风权限。"
            : "请检查播放设备连接和 Windows 音频设置。";
        return $"{label}{problem}{code}。{guide}";
    }

    private sealed record Lane(string Label, AudioDeviceOption Option, MMDevice Device,
        WasapiRecorder Recorder, PcmSegmenter Segmenter);
}
