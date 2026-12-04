using System.IO;
using System.Runtime.InteropServices;

namespace MeetingMinutesAssistant;

internal sealed class PcmSegmenter(AudioTrack track, Action<AudioClip> publish)
{
    public const int SampleRate = 16_000;
    private const int BytesPerMs = SampleRate * sizeof(short) / 1000;
    private const int QuietMs = 950;
    private const int MaxClipMs = 18_000;
    private const double VoiceRms = 0.0018;
    private static readonly byte[] GapSilence = new byte[QuietMs * BytesPerMs];
    private readonly object _gate = new();
    private readonly MemoryStream _pcm = new();
    private readonly byte[] _lead = new byte[150 * BytesPerMs];
    private int _leadLength;
    private long _startMs;
    private long _endMs;
    private long _lastVoiceMs;
    private double _level;

    public void Push(ReadOnlySpan<byte> packet, bool stereo, long startMs)
    {
        var samples = MemoryMarshal.Cast<byte, short>(packet);
        if (!stereo)
        {
            PushMono(samples, startMs);
            return;
        }

        var frames = samples.Length / 2;
        Span<short> mono = frames <= 2048 ? stackalloc short[frames] : new short[frames];
        for (var i = 0; i < frames; i++)
            mono[i] = (short)((samples[2 * i] + samples[2 * i + 1]) / 2);
        PushMono(mono, startMs);
    }

    public double Level(long nowMs) =>
        nowMs - Volatile.Read(ref _endMs) > 250 ? 0 : Volatile.Read(ref _level);

    public void FlushQuiet(long nowMs)
    {
        lock (_gate)
        {
            if (nowMs - _lastVoiceMs >= QuietMs)
                Emit();
        }
    }

    public void Finish()
    {
        lock (_gate)
            Emit();
    }

    private void PushMono(ReadOnlySpan<short> samples, long startMs)
    {
        if (samples.IsEmpty)
            return;
        double squares = 0;
        foreach (var sample in samples)
            squares += (double)sample * sample;
        var rms = Math.Sqrt(squares / samples.Length) / 32768.0;
        var voice = rms >= VoiceRms;
        var bytes = MemoryMarshal.AsBytes(samples);

        lock (_gate)
        {
            startMs = Math.Max(_endMs, startMs);
            var gap = startMs - _endMs;
            if (startMs - _lastVoiceMs >= QuietMs)
                Emit();
            var previousEnd = _endMs;
            Volatile.Write(ref _endMs, startMs + Math.Max(1, bytes.Length / BytesPerMs));
            Volatile.Write(ref _level, Math.Clamp((20 * Math.Log10(Math.Max(rms, 0.0001)) + 60) / 60, 0, 1));

            if (_pcm.Length == 0)
            {
                if (gap > 40)
                    _leadLength = 0;
                if (!voice)
                {
                    RememberLead(bytes);
                    return;
                }

                _startMs = _leadLength == 0 ? startMs : Math.Max(0, previousEnd - _leadLength / BytesPerMs);
                _pcm.Write(_lead.AsSpan(0, _leadLength));
                _leadLength = 0;
            }
            else if (gap > 40)
            {
                _pcm.Write(GapSilence.AsSpan(0, (int)gap * BytesPerMs));
            }

            _pcm.Write(bytes);
            if (voice)
                _lastVoiceMs = _endMs;
            if (_pcm.Length >= MaxClipMs * BytesPerMs)
                Emit();
        }
    }

    private void RememberLead(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= _lead.Length)
        {
            bytes[^_lead.Length..].CopyTo(_lead);
            _leadLength = _lead.Length;
            return;
        }

        var keep = Math.Min(_leadLength, _lead.Length - bytes.Length);
        _lead.AsSpan(_leadLength - keep, keep).CopyTo(_lead);
        bytes.CopyTo(_lead.AsSpan(keep));
        _leadLength = keep + bytes.Length;
    }

    private void Emit()
    {
        if (_pcm.Length == 0)
            return;
        var clip = new AudioClip(new ClipId(track, _startMs, _endMs), _pcm.ToArray());
        _pcm.SetLength(0);
        publish(clip);
    }
}
