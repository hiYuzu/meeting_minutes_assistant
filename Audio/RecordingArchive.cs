using System.IO;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace MeetingMinutesAssistant;

internal sealed class RecordingArchive : IDisposable
{
    private const int FramesPerMs = PcmSegmenter.SampleRate / 1000;
    private const int BatchFrames = 8192;
    private static readonly byte[] Silence = new byte[BatchFrames * sizeof(short)];
    private readonly string _path;
    private readonly FileStream _playback;
    private readonly FileStream _microphone;

    public RecordingArchive(string path)
    {
        _path = path;
        var directory = Path.GetDirectoryName(path)!;
        _playback = OpenTrack(directory);
        try { _microphone = OpenTrack(directory); }
        catch
        {
            _playback.Dispose();
            throw;
        }
    }

    public void Append(bool playback, ReadOnlySpan<short> samples, long startMs)
    {
        var track = playback ? _playback : _microphone;
        var gapBytes = startMs * FramesPerMs * sizeof(short) - track.Position;
        while (gapBytes > 0)
        {
            var count = (int)Math.Min(Silence.Length, gapBytes);
            track.Write(Silence.AsSpan(0, count));
            gapBytes -= count;
        }
        track.Write(MemoryMarshal.AsBytes(samples));
    }

    public void Save(long durationMs) => LocalFiles.Replace(_path, temp =>
    {
        var frames = Math.Max(durationMs * FramesPerMs, Math.Max(_playback.Length, _microphone.Length) / sizeof(short));
        _playback.Position = _microphone.Position = 0;
        using var writer = new WaveFileWriter(temp, new WaveFormat(PcmSegmenter.SampleRate, 16, 2));
        var left = new short[BatchFrames];
        var right = new short[BatchFrames];
        var stereo = new byte[BatchFrames * sizeof(short) * 2];
        var samples = MemoryMarshal.Cast<byte, short>(stereo.AsSpan());
        while (frames > 0)
        {
            var count = (int)Math.Min(BatchFrames, frames);
            ReadTrack(_playback, left.AsSpan(0, count));
            ReadTrack(_microphone, right.AsSpan(0, count));
            for (var frame = 0; frame < count; frame++)
            {
                samples[frame * 2] = left[frame];
                samples[frame * 2 + 1] = right[frame];
            }
            writer.Write(stereo, 0, count * sizeof(short) * 2);
            frames -= count;
        }
    });

    private static void ReadTrack(FileStream track, Span<short> samples)
    {
        var bytes = MemoryMarshal.AsBytes(samples);
        var count = track.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        bytes[count..].Clear();
    }

    private static FileStream OpenTrack(string directory) => new(
        Path.Combine(directory, $".{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite,
        FileShare.None, 8192, FileOptions.DeleteOnClose);

    public void Dispose()
    {
        try { _playback.Dispose(); }
        finally { _microphone.Dispose(); }
    }
}
