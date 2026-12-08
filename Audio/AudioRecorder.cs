using System.Diagnostics;
using System.IO;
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
    private readonly object _gate = new();
    private readonly Lane _playback;
    private readonly Lane _microphone;
    private readonly Action<long>? _endSummarySection;
    private Timer? _flushTimer;
    private long _origin;
    private long _origin100Ns;
    private long _recordedMs;
    private long _sectionStartMs;
    private bool _stopping;
    private RecordingArchive? _archive;

    public AudioRecorder(string? playbackId, string? microphoneId, Action<AudioClip> publish,
        Action<long>? endSummarySection = null)
    {
        _endSummarySection = endSummarySection;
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
    public long ElapsedMs { get { lock (_gate) return CaptureElapsedMs; } }
    public bool IsPaused { get { lock (_gate) return _origin == 0; } }
    public double PlaybackLevel => IsPaused ? 0 : _playback.Segmenter.Level(ElapsedMs);
    public double MicrophoneLevel => IsPaused ? 0 : _microphone.Segmenter.Level(ElapsedMs);
    public AudioDeviceOption PlaybackDevice => _playback.Option;
    public AudioDeviceOption MicrophoneDevice => _microphone.Option;
    public string? ArchiveError { get; private set; }

    private long CaptureElapsedMs => _recordedMs + (_origin == 0 ? 0 : (long)Stopwatch.GetElapsedTime(_origin).TotalMilliseconds);
    private long CapturedEndMs => Math.Max(_playback.Segmenter.EndMs, _microphone.Segmenter.EndMs);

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

    public void Start(string? recordingPath)
    {
        if (recordingPath is not null)
        {
            try { _archive = new RecordingArchive(recordingPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ArchiveFailed(); }
        }
        Resume();
        _flushTimer = new Timer(_ => FlushQuiet(), null, 160, 160);
    }

    public void Resume()
    {
        lock (_gate)
        {
            _origin = Stopwatch.GetTimestamp();
            _origin100Ns = (long)(_origin * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));
        }
        StartLane(_playback);
        StartLane(_microphone);
    }

    public Task PauseAsync()
    {
        lock (_gate)
        {
            Freeze();
            if (!CutSummarySection(_recordedMs, paused: true))
                FinishSegments();
        }
        _playback.Recorder.StopRecording();
        _microphone.Recorder.StopRecording();
        return Task.WhenAll(_playback.Stopped!.Task, _microphone.Stopped!.Task);
    }

    public async Task StopAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            Freeze();
        }
        _playback.Recorder.StopRecording();
        _microphone.Recorder.StopRecording();
        if (_flushTimer is not null)
            await _flushTimer.DisposeAsync();

        try
        {
            await Task.WhenAll(_playback.Recorder.DisposeAsync().AsTask(), _microphone.Recorder.DisposeAsync().AsTask());
        }
        finally
        {
            _playback.Device.Dispose();
            _microphone.Device.Dispose();
            FinishSegments();
            if (_archive is { } archive)
            {
                _archive = null;
                await Task.Run(() =>
                {
                    try { using (archive) archive.Save(_recordedMs); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        ArchiveFailed();
                    }
                });
            }
        }
    }

    private void Freeze()
    {
        _recordedMs = Math.Max(CaptureElapsedMs, CapturedEndMs);
        _origin = 0;
    }

    private void FinishSegments()
    {
        _playback.Segmenter.Finish();
        _microphone.Segmenter.Finish();
    }

    private void FlushQuiet()
    {
        lock (_gate)
        {
            if (_origin == 0)
                return;

            var now = CaptureElapsedMs;
            _playback.Segmenter.FlushQuiet(now);
            _microphone.Segmenter.FlushQuiet(now);
            CutSummarySection(now);
        }
    }

    private bool CutSummarySection(long now, bool paused = false)
    {
        var quietMs = now - Math.Max(_playback.Segmenter.LastVoiceMs, _microphone.Segmenter.LastVoiceMs);
        if (_endSummarySection is null || !IsSummaryCutDue(now - _sectionStartMs, quietMs, paused))
            return false;

        FinishSegments();
        _sectionStartMs = Math.Max(now, CapturedEndMs);
        _endSummarySection(_sectionStartMs);
        return true;
    }

    internal static bool IsSummaryCutDue(long sectionMs, long quietMs, bool paused = false) =>
        sectionMs >= 24_000 || (sectionMs >= 18_000 && (paused || quietMs >= PcmSegmenter.QuietMs));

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
            var lane = new Lane(label, option, device, recorder, new PcmSegmenter(track, publish));
            recorder.DataAvailable += (data, flags, _, qpc) =>
            {
                lock (_gate)
                {
                    if (_origin == 0)
                        return;

                    var now = CaptureElapsedMs - _recordedMs;
                    var start = (qpc - _origin100Ns) / TimeSpan.TicksPerMillisecond;
                    if (qpc <= 0 || start < -100 || start > now + 100 || (flags & AudioClientBufferFlags.TimestampError) != 0)
                        start = now - data.Length / recorder.WaveFormat.BlockAlign * 1000L / PcmSegmenter.SampleRate;
                    PushPacket(lane.Segmenter, data, playback, _recordedMs + Math.Max(0, start));
                }
            };
            recorder.RecordingStopped += (_, args) =>
            {
                bool unexpected;
                lock (_gate)
                    unexpected = !_stopping && (_origin != 0 || args.Exception is not null);
                lane.Stopped?.TrySetResult();
                if (unexpected)
                    Faulted?.Invoke(AudioError(label, "录音中断", args.Exception));
            };

            return lane;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            device?.Dispose();
            throw new InvalidOperationException(AudioError(label, "设备无法打开", error), error);
        }
    }

    private void PushPacket(PcmSegmenter segmenter, ReadOnlySpan<byte> data, bool playback, long startMs)
    {
        var samples = MemoryMarshal.Cast<byte, short>(data);
        if (!playback)
        {
            PushSamples(segmenter, samples, playback, startMs);
            return;
        }

        var frames = samples.Length / 2;
        Span<short> mono = frames <= 2048 ? stackalloc short[frames] : new short[frames];
        for (var frame = 0; frame < frames; frame++)
            mono[frame] = (short)((samples[frame * 2] + samples[frame * 2 + 1]) / 2);
        PushSamples(segmenter, mono, playback, startMs);
    }

    private void PushSamples(PcmSegmenter segmenter, ReadOnlySpan<short> samples, bool playback, long startMs)
    {
        if (_archive is { } archive)
        {
            try { archive.Append(playback, samples, startMs); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _archive = null;
                try { archive.Dispose(); }
                catch (Exception closeError) when (closeError is IOException or UnauthorizedAccessException) { }
                ArchiveFailed();
            }
        }
        segmenter.Push(samples, startMs);
    }

    private void ArchiveFailed() => ArchiveError = "录音文件无法独立保存。请检查磁盘空间和本机数据目录权限。";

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
        lane.Stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
        WasapiRecorder Recorder, PcmSegmenter Segmenter)
    {
        public TaskCompletionSource? Stopped { get; set; }
    }
}
