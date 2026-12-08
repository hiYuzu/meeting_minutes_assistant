using System.ComponentModel;
using System.IO;
using System.Text.Json;
using NAudio.Wave;

namespace MeetingMinutesAssistant;

internal sealed class MeetingStore : INotifyPropertyChanged
{
    private readonly string _folder;
    private string? _backgroundStatus;

    private MeetingStore(string folder, MeetingInfo info)
    {
        _folder = Path.GetFullPath(folder);
        Info = info;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public MeetingInfo Info { get; private set; }
    public string? BackgroundError { get; set; }
    public string? BackgroundStatus
    {
        get => _backgroundStatus;
        set
        {
            if (_backgroundStatus == value)
                return;
            _backgroundStatus = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BackgroundStatus)));
        }
    }

    public static string Root => Path.Combine(AppSettings.LocalDirectory, "meetings");

    private string RecordId => Path.GetFileName(_folder);
    private string InfoPath => Path.Combine(_folder, "meeting.json");
    private string MinutesPath => Path.Combine(_folder, "minutes.json");
    private const string RecordingFileName = "recording.wav";
    private const string LiveSummariesFileName = "live-summaries.json";
    public string RecordingPath => Path.Combine(_folder, RecordingFileName);
    private string LiveSummariesPath => Path.Combine(_folder, LiveSummariesFileName);
    private const string TimingFileName = "processing-timing.json";
    private string TimingPath => Path.Combine(_folder, TimingFileName);
    private string RenamePath => Path.Combine(_folder, "rename.json");

    public static MeetingStore Create(string root, string documentDirectory, string title, DateTimeOffset start,
        Action<string>? reserveRecord = null)
    {
        var store = Prepare(root, documentDirectory, title, start);
        reserveRecord?.Invoke(store.RecordId);
        LocalFiles.WriteJson(store.InfoPath, store.Info);
        return store;
    }

    public void ImportRecording(string audioPath, CancellationToken cancellation, Action<string>? reserveRecord = null)
    {
        // Keep startup cleanup away from this import before its first file is written.
        reserveRecord?.Invoke(RecordId);
        try
        {
            var duration = AudioFileImporter.SaveClips(audioPath, SaveAudio, cancellation);
            cancellation.ThrowIfCancellationRequested();
            var imported = Info with { ImportedDurationMs = duration };
            // History only sees the meeting after the full file has been staged.
            LocalFiles.WriteJson(InfoPath, imported);
            Info = imported;
        }
        catch
        {
            try { CleanupIncompleteImport(_folder); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public static MeetingStore Prepare(string root, string documentDirectory, string title, DateTimeOffset start)
    {
        var id = Guid.NewGuid().ToString("N");
        title = string.IsNullOrWhiteSpace(title) ? "未命名会议" : title.Trim();
        var document = Path.Combine(documentDirectory, DocumentName(start, title, id));
        return new MeetingStore(Path.Combine(root, id), new MeetingInfo(title, start, document));
    }

    public static MeetingStore[] OpenHistory(string root, Func<string, bool>? skipRecord = null)
    {
        if (!Directory.Exists(root))
            return [];

        var history = new List<MeetingStore>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var id = Path.GetFileName(directory);
            if (!Guid.TryParseExact(id, "N", out _) || skipRecord?.Invoke(id) == true)
                continue;
            var path = Path.Combine(directory, "meeting.json");
            try
            {
                if (!File.Exists(path))
                {
                    CleanupIncompleteImport(directory);
                    continue;
                }

                if (LocalFiles.ReadJson<MeetingInfo>(path) is { Title.Length: > 0, DocumentPath.Length: > 0 } meeting)
                {
                    var store = new MeetingStore(directory, meeting);
                    history.Add(store);
                    store.RecoverRename();
                    _ = store.PendingClips();
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                // Keep other meetings available if this folder cannot be read.
            }
        }

        return history.OrderByDescending(meeting => meeting.Info.StartedAt).ToArray();
    }

    private static void CleanupIncompleteImport(string directory)
    {
        var folder = new DirectoryInfo(directory);
        if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0)
            return;

        var entries = folder.GetFileSystemInfos();
        if (entries.Any(entry => (entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
            || !IsImportScratchFile(entry.Name)))
            return;

        foreach (var entry in entries)
            entry.Delete();
        folder.Delete();
    }

    private static bool IsImportScratchFile(string name) => IsTemporaryFile(name)
        || (Path.GetExtension(name) == ".wav"
            && ClipId.TryParse(Path.GetFileNameWithoutExtension(name), out var clip)
            && clip.Track == AudioTrack.Imported && name == clip.FileStem + ".wav");

    private static bool IsTemporaryFile(string name) => name.Length == 37 && name[0] == '.'
        && Path.GetExtension(name) == ".tmp" && Guid.TryParseExact(name[1..^4], "N", out _);

    public void Rename(string title)
    {
        title = title.Trim();
        if (title.Length is < 1 or > 60)
            throw new ArgumentException("请输入 1 到 60 个字符的会议名称。", nameof(title));
        if (title == Info.Title)
            return;

        CheckMeetingFolder();
        var previous = ManagedDocument(Info.DocumentPath);
        var directory = Path.GetDirectoryName(previous)!;
        var next = Path.Combine(directory, DocumentName(Info.StartedAt, title, RecordId));
        var renamed = Info with { Title = title, DocumentPath = next };
        if (string.Equals(previous, next, StringComparison.Ordinal))
        {
            WriteRenamedInfo(renamed);
            UpdateTitle(renamed);
            return;
        }

        if (!string.Equals(previous, next, StringComparison.OrdinalIgnoreCase) && File.Exists(next))
            throw new IOException("纪要目录已存在同名文件，请换一个会议名称。");

        LocalFiles.WriteJson(RenamePath, renamed);
        try
        {
            File.Move(previous, next);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // A meeting can be renamed before its document has been created.
            LocalFiles.TryDelete(RenamePath);
            WriteRenamedInfo(renamed);
            UpdateTitle(renamed);
            return;
        }
        catch
        {
            LocalFiles.TryDelete(RenamePath);
            throw;
        }

        CommitMovedDocument(renamed);
    }

    public void Delete()
    {
        CheckMeetingFolder();
        var document = ManagedDocument(Info.DocumentPath);
        var files = Directory.GetFiles(_folder);
        try { File.Delete(document); }
        catch (DirectoryNotFoundException) { }

        // Keep the history entry available for another attempt if an audio or
        // transcript file is still locked. Only remove files this meeting owns.
        foreach (var path in files)
        {
            var name = Path.GetFileName(path);
            var extension = Path.GetExtension(path);
            if (name is "minutes.json" or "rename.json" or TimingFileName or RecordingFileName or LiveSummariesFileName
                || (extension is ".wav" or ".txt" && ClipId.TryParse(Path.GetFileNameWithoutExtension(path), out _))
                || IsTemporaryFile(name))
                File.Delete(path);
        }

        File.Delete(InfoPath);
        if (!Directory.EnumerateFileSystemEntries(_folder).Any())
        {
            try { Directory.Delete(_folder); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string DocumentName(DateTimeOffset start, string title, string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var fileTitle = new string(title.Select(ch => invalid.Contains(ch) ? '＿' : ch).ToArray()).Trim().TrimEnd('.');
        return $"{start:yyyyMMdd_HHmmss}_{fileTitle}_{id[..8]}.docx";
    }

    private void CheckMeetingFolder()
    {
        if (!Guid.TryParseExact(RecordId, "N", out _)
            || (File.GetAttributes(_folder) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("无法确认本地会议数据目录。");
    }

    private string ManagedDocument(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetFileName(path)
            .EndsWith($"_{RecordId[..8]}.docx", StringComparison.OrdinalIgnoreCase))
            throw new IOException("无法确认本地 Word 文档的文件名。");
        return path;
    }

    private void WriteRenamedInfo(MeetingInfo renamed)
    {
        // A rename leaves the exported document as current as it was before,
        // including when someone has edited the document in Word.
        var previousWrite = File.GetLastWriteTimeUtc(InfoPath);
        LocalFiles.Replace(InfoPath, temp =>
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(renamed, LocalFiles.Json));
            File.SetLastWriteTimeUtc(temp, previousWrite);
        });
    }

    private void UpdateTitle(MeetingInfo renamed)
    {
        Info = renamed;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Info)));
    }

    private void CommitMovedDocument(MeetingInfo renamed)
    {
        try
        {
            WriteRenamedInfo(renamed);
            LocalFiles.TryDelete(RenamePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The intent and the moved document can still be recovered together.
        }
        UpdateTitle(renamed);
    }

    private void RecoverRename()
    {
        if (!File.Exists(RenamePath))
            return;

        var renamed = LocalFiles.ReadJson<MeetingInfo>(RenamePath);
        if (renamed is null || renamed.DocumentPath == Info.DocumentPath)
        {
            LocalFiles.TryDelete(RenamePath);
            return;
        }

        CheckMeetingFolder();
        var previous = ManagedDocument(Info.DocumentPath);
        var next = ManagedDocument(renamed.DocumentPath);
        var directory = Path.GetDirectoryName(previous)!;
        var sameName = string.Equals(previous, next, StringComparison.OrdinalIgnoreCase);
        if (string.Equals(directory, Path.GetDirectoryName(next), StringComparison.OrdinalIgnoreCase)
            && File.Exists(next)
            && (sameName
                ? Directory.EnumerateFiles(directory, Path.GetFileName(next)).Any(path =>
                    string.Equals(Path.GetFileName(path), Path.GetFileName(next), StringComparison.Ordinal))
                : !File.Exists(previous)))
            CommitMovedDocument(Info with { Title = renamed.Title, DocumentPath = next });
        else
            LocalFiles.TryDelete(RenamePath);
    }

    public void End(DateTimeOffset end, string? notice, long durationMs)
    {
        var updated = Info with
        {
            EndedAt = end < Info.StartedAt ? Info.StartedAt : end,
            RecordedDurationMs = durationMs,
            RecordingNotice = notice
        };
        LocalFiles.WriteJson(InfoPath, updated);
        Info = updated;
    }

    public string WavePath(ClipId id) => Path.Combine(_folder, id.FileStem + ".wav");
    private string TextPath(ClipId id) => Path.Combine(_folder, id.FileStem + ".txt");

    public void SaveAudio(AudioClip clip) => LocalFiles.Replace(WavePath(clip.Id), temp =>
    {
        using var writer = new WaveFileWriter(temp, new WaveFormat(PcmSegmenter.SampleRate, 16, 1));
        writer.Write(clip.Pcm, 0, clip.Pcm.Length);
    });

    public TranscriptLine SaveTranscript(ClipId id, string text)
    {
        LocalFiles.Replace(TextPath(id), temp => File.WriteAllText(temp, text));
        LocalFiles.TryDelete(WavePath(id));
        return new TranscriptLine(id, text);
    }

    public void SaveMinutes(Minutes minutes) => LocalFiles.WriteJson(MinutesPath, minutes);

    public void SaveLiveSummaries(LiveSummarySection[] sections) => LocalFiles.WriteJson(LiveSummariesPath, sections);

    private LiveSummarySection[] ReadLiveSummaries()
    {
        try { return File.Exists(LiveSummariesPath) ? LocalFiles.ReadJson<LiveSummarySection[]>(LiveSummariesPath) ?? [] : []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public void SaveTiming(ProcessingTiming timing)
    {
        try { LocalFiles.WriteJson(TimingPath, timing); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // An unavailable timing file should not prevent access to the meeting.
        }
    }

    private ProcessingTiming? ReadTiming()
    {
        try { return File.Exists(TimingPath) ? LocalFiles.ReadJson<ProcessingTiming>(TimingPath) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public ClipId[] PendingClips()
    {
        // Retry deleting WAV files that were locked when their transcripts were saved.
        var pending = new List<ClipId>();
        var canCleanUp = (File.GetAttributes(_folder) & FileAttributes.ReparsePoint) == 0;
        foreach (var clip in ListClips("*.wav"))
        {
            if (!File.Exists(TextPath(clip)))
                pending.Add(clip);
            else if (canCleanUp)
                LocalFiles.TryDelete(WavePath(clip));
        }
        return pending.ToArray();
    }

    public MeetingSnapshot Read()
    {
        var pending = PendingClips();
        var textFiles = ListClips("*.txt").ToArray();
        var transcript = textFiles.Select(id => new TranscriptLine(id, File.ReadAllText(TextPath(id))))
            .Where(line => !string.IsNullOrWhiteSpace(line.Text)).ToArray();
        var minutes = File.Exists(MinutesPath) ? LocalFiles.ReadJson<Minutes>(MinutesPath) : null;

        var current = false;
        if (File.Exists(Info.DocumentPath))
        {
            var documentTime = File.GetLastWriteTimeUtc(Info.DocumentPath);
            current = documentTime >= File.GetLastWriteTimeUtc(InfoPath)
                && documentTime >= File.GetLastWriteTimeUtc(MinutesPath)
                && textFiles.All(id => documentTime >= File.GetLastWriteTimeUtc(TextPath(id)))
                && pending.All(id => documentTime >= File.GetLastWriteTimeUtc(WavePath(id)));
        }
        return new MeetingSnapshot(Info, pending, transcript, minutes, current, ReadTiming(), ReadLiveSummaries());
    }

    public void EndInterrupted()
    {
        if (Info.DurationMs is not null)
            return;
        var lastMs = ListClips("*.wav").Concat(ListClips("*.txt")).Select(clip => clip.EndMs).DefaultIfEmpty().Max();
        End(Info.StartedAt.AddMilliseconds(lastMs), "录音上次未正常结束，文档基于已保存的分段。", lastMs);
    }

    private IEnumerable<ClipId> ListClips(string pattern)
    {
        var clips = new List<ClipId>();
        foreach (var path in Directory.EnumerateFiles(_folder, pattern))
        {
            if (ClipId.TryParse(Path.GetFileNameWithoutExtension(path), out var id))
                clips.Add(id);
        }

        return clips.OrderBy(id => id.StartMs).ThenBy(id => id.Track).ThenBy(id => id.EndMs);
    }
}
