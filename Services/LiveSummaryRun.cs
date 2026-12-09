using System.IO;

namespace MeetingMinutesAssistant;

internal sealed record LiveSummaryInput(long StartMs, long EndMs, TranscriptLine[] Target, TranscriptLine[] Previous,
    TranscriptLine[] Following, LiveSummarySection[] EarlierSummaries, bool HasPendingTranscript);

internal sealed class LiveSummaryRun
{
    private const long DelayMs = 20_000;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(12);
    private readonly object _gate = new();
    private readonly List<Stage> _stages = [new(0)];
    private readonly Dictionary<ClipId, Stage> _clipStages = [];
    private readonly MeetingStore _store;
    private readonly DeepSeekClient _api;
    private readonly Func<long> _elapsedMs;
    private readonly Action<LiveSummarySection[]> _publish;
    private readonly CancellationTokenSource _stop;
    private readonly Task _worker;
    private string? _error;

    private sealed class Stage(long startMs)
    {
        public long StartMs { get; } = startMs;
        public long? EndMs { get; set; }
        public Dictionary<ClipId, string?> Text { get; } = [];
        public int Revision { get; set; }
        public Revision? PublishedRevision { get; set; }
        public LiveSummarySection? Summary { get; set; }
    }

    private readonly record struct Revision(int Target, int Previous, int Following);
    private sealed record Work(Stage Stage, Revision Revision, LiveSummaryInput Input);

    public LiveSummaryRun(MeetingStore store, DeepSeekClient api, Func<long> elapsedMs,
        Action<LiveSummarySection[]> publish, CancellationToken cancellation)
    {
        _store = store;
        _api = api;
        _elapsedMs = elapsedMs;
        _publish = publish;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _worker = Task.Run(ProcessAsync);
    }

    public string? Error => Volatile.Read(ref _error);

    public void AddClip(ClipId clip)
    {
        lock (_gate)
        {
            var stage = _stages[^1];
            _clipStages.Add(clip, stage);
            stage.Text.Add(clip, null);
        }
    }

    public void Cut(long endMs)
    {
        lock (_gate)
        {
            _stages[^1].EndMs = endMs;
            _stages.Add(new Stage(endMs));
        }
    }

    public void Accept(TranscriptLine line)
    {
        lock (_gate)
        {
            if (!_clipStages.TryGetValue(line.Id, out var stage) || stage.Text[line.Id] == line.Text)
                return;
            stage.Text[line.Id] = line.Text;
            stage.Revision++;
        }
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        try { await _worker.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }

    private async Task ProcessAsync()
    {
        var cancellation = _stop.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
            {
                if (NextWork(_elapsedMs()) is not { } work)
                    continue;
                try
                {
                    var input = work.Input;
                    var text = input.Target.Length == 0 ? null
                        : await _api.SummarizeStageAsync(_store.Info.Title, input, cancellation).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    var summary = text is null ? null
                        : new LiveSummarySection(input.StartMs, input.EndMs, text, input.HasPendingTranscript);
                    Save(work, summary);
                    Volatile.Write(ref _error, null);
                }
                catch (DeepSeekException error)
                {
                    Volatile.Write(ref _error, error.RetryDelay is null ? error.Message : null);
                    await Task.Delay(error.RetryDelay is { } retry && retry > RetryDelay ? retry : RetryDelay,
                        cancellation).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Volatile.Write(ref _error, "实时总结暂时无法保存。请检查本机数据目录权限和磁盘空间。");
                    await Task.Delay(RetryDelay, cancellation).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private Work? NextWork(long elapsedMs)
    {
        lock (_gate)
        {
            (int Index, Revision Revision)? candidate = null;
            for (var index = 0; index < _stages.Count; index++)
            {
                var stage = _stages[index];
                if (stage.EndMs is not { } end || elapsedMs - end < DelayMs)
                    break;

                var previous = index == 0 ? null : _stages[index - 1];
                var following = _stages[index + 1];
                var revision = new Revision(stage.Revision, previous?.Revision ?? 0, following.Revision);
                if (stage.PublishedRevision == revision || (stage.Summary is null && !stage.Text.Values.Any(HasText)))
                    continue;

                // New stages take priority while older ones catch up with revisions.
                if (stage.Summary is null)
                    return CreateWork(index, revision);
                candidate ??= (index, revision);
            }

            return candidate is { } pending ? CreateWork(pending.Index, pending.Revision) : null;
        }
    }

    private Work CreateWork(int index, Revision revision)
    {
        var stage = _stages[index];
        var earlier = _stages.Take(index).Reverse().Select(item => item.Summary)
            .OfType<LiveSummarySection>().Take(3).Reverse().ToArray();
        var input = new LiveSummaryInput(stage.StartMs, stage.EndMs!.Value, Transcript(stage),
            index == 0 ? [] : Transcript(_stages[index - 1]), Transcript(_stages[index + 1]), earlier,
            stage.Text.Values.Any(text => text is null));
        return new Work(stage, revision, input);
    }

    private static bool HasText(string? text) => !string.IsNullOrWhiteSpace(text);

    private static TranscriptLine[] Transcript(Stage stage) => stage.Text.Where(item => HasText(item.Value))
        .OrderBy(item => item.Key.StartMs).ThenBy(item => item.Key.Track).ThenBy(item => item.Key.EndMs)
        .Select(item => new TranscriptLine(item.Key, item.Value!)).ToArray();

    private void Save(Work work, LiveSummarySection? summary)
    {
        LiveSummarySection[] sections;
        lock (_gate)
        {
            if (work.Stage.Revision != work.Revision.Target)
                return;
            if (work.Stage.Summary == summary)
            {
                work.Stage.PublishedRevision = work.Revision;
                return;
            }
            sections = _stages.Select(stage => stage == work.Stage ? summary : stage.Summary)
                .OfType<LiveSummarySection>().ToArray();
        }

        _store.SaveLiveSummaries(sections);
        lock (_gate)
        {
            work.Stage.Summary = summary;
            work.Stage.PublishedRevision = work.Revision;
        }
        _publish(sections);
    }
}
