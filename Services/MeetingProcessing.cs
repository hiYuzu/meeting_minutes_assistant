using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;

namespace MeetingMinutesAssistant;

internal sealed class TranscriptionRun
{
    private readonly Channel<ClipId> _queue = Channel.CreateUnbounded<ClipId>(new UnboundedChannelOptions
    {
        SingleReader = true
    });
    private readonly MeetingStore _store;
    private readonly DeepSeekClient _api;
    private readonly CancellationToken _cancellation;
    private readonly Action<TranscriptLine> _liveText;
    private readonly Task _worker;
    private readonly Action<string>? _audioFault;
    private int _saved;
    private int _recognized;
    private string? _error;
    private string? _recordingError;
    private DateTimeOffset? _resumeAfter;

    public TranscriptionRun(MeetingStore store, DeepSeekClient api, CancellationToken cancellation,
        Action<TranscriptLine> liveText, Action<string>? audioFault = null)
    {
        _store = store;
        _api = api;
        _cancellation = cancellation;
        _liveText = liveText;
        _audioFault = audioFault;
        _worker = ConsumeAsync();
    }

    public int Pending => Math.Max(0, Volatile.Read(ref _saved) - Volatile.Read(ref _recognized));
    public string? Error => Volatile.Read(ref _error);
    public string? RecordingError => Volatile.Read(ref _recordingError);

    public void Record(AudioClip clip)
    {
        try
        {
            _store.SaveAudio(clip);
            Enqueue(clip.Id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            const string message = "有录音片段未能写入本机。请检查磁盘空间和配置目录权限。";
            if (Interlocked.CompareExchange(ref _recordingError, message, null) is null)
                _audioFault?.Invoke(message);
        }
    }

    public void Enqueue(ClipId clip)
    {
        Interlocked.Increment(ref _saved);
        _queue.Writer.TryWrite(clip);
    }

    public async Task CompleteAsync(bool resumePending = false)
    {
        _queue.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
        if (!resumePending || _resumeAfter is not { } resumeAfter || _cancellation.IsCancellationRequested)
            return;

        try
        {
            var delay = resumeAfter - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, _cancellation).ConfigureAwait(false);

            Volatile.Write(ref _error, null);
            foreach (var clip in _store.PendingClips())
            {
                if (!await TranscribeClipAsync(clip).ConfigureAwait(false))
                    break;
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
    }

    private async Task ConsumeAsync()
    {
        try
        {
            await foreach (var clip in _queue.Reader.ReadAllAsync(_cancellation).ConfigureAwait(false))
            {
                if (!await TranscribeClipAsync(clip).ConfigureAwait(false))
                    break;
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        finally
        {
            _queue.Writer.TryComplete();
        }
    }

    private async Task<bool> TranscribeClipAsync(ClipId clip)
    {
        _cancellation.ThrowIfCancellationRequested();
        try
        {
            var text = await _api.TranscribeAsync(_store.WavePath(clip), _cancellation).ConfigureAwait(false);
            var line = _store.SaveTranscript(clip, text);
            Interlocked.Increment(ref _recognized);
            if (line.Text.Length > 0)
                _liveText(line);
            return true;
        }
        catch (DeepSeekException error)
        {
            Volatile.Write(ref _error, error.Message);
            _resumeAfter = error.RetryDelay is { } delay ? DateTimeOffset.UtcNow + delay : null;
            return !error.StopTranscribing;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Volatile.Write(ref _error, "无法读取录音或保存转写。请检查配置目录权限和磁盘空间。");
            _resumeAfter = null;
            return false;
        }
    }
}

internal sealed record ProcessingResult(MeetingSnapshot Snapshot, string? Error);

internal static class MeetingProcessing
{
    public const string TranscribingStatus = "正在转写剩余录音";
    public const string SummarizingStatus = "DeepSeek 正在生成会议纪要";
    public const string SavingStatus = "正在保存 Word 文档";

    public static async Task<ProcessingResult> FinishAsync(MeetingStore store, DeepSeekClient? api,
        TranscriptionRun? run, Action<string> status, CancellationToken cancellation, bool stoppedRecording = false,
        bool useExistingTranscript = false)
    {
        long? transcriptionMs = null;
        long? summaryMs = null;
        if (run is not null)
        {
            status(TranscribingStatus);
            var started = Stopwatch.GetTimestamp();
            await run.CompleteAsync(resumePending: stoppedRecording).ConfigureAwait(false);
            transcriptionMs = ElapsedMilliseconds(started);
        }

        var snapshot = store.Read();
        var error = run?.Error;
        if ((snapshot.Pending.Count == 0 || useExistingTranscript) && snapshot.Transcript.Count > 0 && !snapshot.MinutesAreCurrent
            && api is not null && !cancellation.IsCancellationRequested)
        {
            status(SummarizingStatus);
            var started = Stopwatch.GetTimestamp();
            try
            {
                var minutes = await api.SummarizeAsync(snapshot, cancellation).ConfigureAwait(false);
                summaryMs = ElapsedMilliseconds(started);
                minutes = minutes with { MissingClips = snapshot.Pending.Count > 0 ? snapshot.Pending.ToArray() : null };
                store.SaveMinutes(minutes);
                snapshot = snapshot with { Minutes = minutes, DocumentIsCurrent = false };
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (DeepSeekException failure) { error = failure.Message; }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException)
            {
                error = "纪要暂时无法保存在本机。请检查配置目录权限和磁盘空间。";
            }
            summaryMs ??= ElapsedMilliseconds(started);
        }

        if (!snapshot.DocumentIsCurrent)
        {
            status(SavingStatus);
            try
            {
                WordExporter.Save(snapshot);
                snapshot = store.Read();
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
            {
                const string message = "Word 文档暂时无法保存。请检查纪要目录，或关闭已打开的同名文档后重试。";
                error = string.IsNullOrEmpty(error) ? message : error + " " + message;
            }
        }

        if (transcriptionMs is not null || summaryMs is not null)
        {
            var timing = new ProcessingTiming(transcriptionMs ?? snapshot.Timing?.TranscriptionMs,
                summaryMs ?? snapshot.Timing?.SummaryMs);
            store.SaveTiming(timing);
            snapshot = snapshot with { Timing = timing };
        }

        return new ProcessingResult(snapshot, error);
    }

    private static long ElapsedMilliseconds(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
