using System.Globalization;
using System.Text.Json.Serialization;

namespace MeetingMinutesAssistant;

internal enum AudioTrack
{
    Playback = 0,
    Microphone = 1,
    Imported = 2
}

internal readonly record struct ClipId(AudioTrack Track, long StartMs, long EndMs)
{
    [JsonIgnore]
    public string FileStem => FormattableString.Invariant($"{StartMs:D10}-{EndMs:D10}-{(int)Track}");
    [JsonIgnore]
    public string Source => Track switch
    {
        AudioTrack.Microphone => "我",
        AudioTrack.Imported => "导入录音",
        _ => "电脑播放"
    };
    [JsonIgnore]
    public string Time => $"{FormatTime(StartMs)} – {FormatTime(EndMs)}";

    public static string FormatTime(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return FormattableString.Invariant($"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}");
    }

    public static bool TryParse(string fileStem, out ClipId id)
    {
        var parts = fileStem.Split('-');
        if (parts.Length == 3
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end)
            && end >= start && end <= TimeSpan.MaxValue.TotalMilliseconds
            && parts[2] is "0" or "1" or "2")
        {
            var track = parts[2] switch
            {
                "1" => AudioTrack.Microphone,
                "2" => AudioTrack.Imported,
                _ => AudioTrack.Playback
            };
            id = new ClipId(track, start, end);
            return true;
        }

        id = default;
        return false;
    }
}

internal sealed record AudioClip(ClipId Id, byte[] Pcm);
internal sealed record TranscriptLine(ClipId Id, string Text)
{
    public string Time => Id.Time;
    public string Source => Id.Source;
    public bool IsMicrophone => Id.Track == AudioTrack.Microphone;
}

internal sealed record MeetingInfo(
    string Title, DateTimeOffset StartedAt, string DocumentPath,
    DateTimeOffset? EndedAt = null, string? RecordingNotice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ImportedDurationMs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RecordedDurationMs = null)
{
    public string StartLabel => StartedAt.ToString("yyyy-MM-dd  HH:mm");
    [JsonIgnore]
    public long? DurationMs => ImportedDurationMs ?? RecordedDurationMs ?? (EndedAt is { } end
        ? (long)(end - StartedAt).TotalMilliseconds : null);
}

internal sealed record LiveSummarySection(long StartMs, long EndMs, string Text, bool HasPendingTranscript)
{
    [JsonIgnore]
    public string Time => $"{ClipId.FormatTime(StartMs)} – {ClipId.FormatTime(EndMs)}";
}

internal sealed record ActionItem(string Task, string Owner, string Due);
internal sealed record MinuteSection(string Heading, string[] Lines, bool IsList = false);

internal sealed record Minutes(
    string Overview, string[] Discussion, string[] Decisions, ActionItem[] Actions, string[] OpenQuestions)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClipId[]? MissingClips { get; init; }

    [JsonIgnore]
    public bool IsPartial => MissingClips is { Length: > 0 };

    public bool IsValid() =>
        !string.IsNullOrWhiteSpace(Overview)
        && Discussion is not null && Decisions is not null && OpenQuestions is not null
        && Actions is not null && Actions.All(item => !string.IsNullOrWhiteSpace(item?.Task));

    public MinuteSection[] Sections()
    {
        MinuteSection[] sections =
        [
            new("会议概述", [Overview]),
            new("讨论要点", Discussion, true),
            new("会议决定", Decisions, true),
            new("后续行动", Actions.Select(item =>
                $"{item.Task}（负责人：{Named(item.Owner)}，截止时间：{Named(item.Due)}）").ToArray(), true),
            new("待确认事项", OpenQuestions, true)
        ];
        if (MissingClips is not { Length: > 0 } missing)
            return sections;

        return [.. sections, new("未纳入纪要的录音", missing.Select(clip => $"{clip.Time}  {clip.Source}").ToArray(), true)];
    }

    private static string Named(string? value) => string.IsNullOrWhiteSpace(value) ? "未明确" : value;
}

internal sealed record MeetingSnapshot(
    MeetingInfo Info, IReadOnlyList<ClipId> Pending, IReadOnlyList<TranscriptLine> Transcript,
    Minutes? Minutes, bool DocumentIsCurrent, ProcessingTiming? Timing, IReadOnlyList<LiveSummarySection> LiveSummaries)
{
    public bool MinutesAreCurrent => Minutes is { } minutes && Pending.SequenceEqual(minutes.MissingClips ?? []);

    public bool CanGeneratePartialMinutes => Pending.Count > 0 && Transcript.Count > 0
        && (!MinutesAreCurrent || !DocumentIsCurrent);

    public bool Complete => Info.DurationMs is not null && Pending.Count == 0
        && (Transcript.Count == 0 || MinutesAreCurrent) && DocumentIsCurrent;
}

internal sealed record ProcessingTiming(long? TranscriptionMs, long? SummaryMs);
