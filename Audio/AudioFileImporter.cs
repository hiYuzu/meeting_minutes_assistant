using System.IO;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace MeetingMinutesAssistant;

internal static class AudioFileImporter
{
    public static long SaveClips(string path, Action<AudioClip> save, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var format = new WaveFormat(PcmSegmenter.SampleRate, 16, 1);
        var bytesPerMs = format.AverageBytesPerSecond / 1000;
        var packet = new byte[80 * bytesPerMs];
        var segmenter = new PcmSegmenter(AudioTrack.Imported, save);
        using var reader = new MediaFoundationReader(path);
        using var resampler = new MediaFoundationResampler(reader, format);

        long totalBytes = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var count = resampler.Read(packet);
            if (count == 0)
                break;
            segmenter.Push(MemoryMarshal.Cast<byte, short>(packet.AsSpan(0, count)), totalBytes / bytesPerMs);
            totalBytes += count;
        }

        if (totalBytes == 0)
            throw new InvalidDataException("录音文件中没有可读取的音频。");

        segmenter.Finish();
        return (totalBytes + bytesPerMs - 1) / bytesPerMs;
    }
}
