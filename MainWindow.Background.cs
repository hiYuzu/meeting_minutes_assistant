using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace MeetingMinutesAssistant;

public partial class MainWindow
{
    private static readonly string[] RecordingExtensions = [".wav", ".mp3", ".m4a", ".aac", ".flac", ".wma"];
    private readonly Dictionary<MeetingStore, BackgroundMeeting> _backgroundMeetings = [];
    private readonly CancellationTokenSource _backgroundCancellation = new();
    private Task _backgroundQueue = Task.CompletedTask;
    private string? _importNotice;

    private sealed class BackgroundMeeting(MeetingStore meeting, string? sourcePath, bool useExistingTranscript)
    {
        public MeetingStore Meeting { get; } = meeting;
        public string? SourcePath { get; } = sourcePath;
        public bool UseExistingTranscript { get; } = useExistingTranscript;
        public bool IsStored => SourcePath is null || Meeting.Info.ImportedDurationMs is not null;
        public TranscriptionRun? Run { get; set; }
        public Task Work { get; set; } = Task.CompletedTask;
    }

    private BackgroundMeeting? SelectedBackgroundMeeting =>
        _phase == Phase.History && _meeting is { } meeting ? _backgroundMeetings.GetValueOrDefault(meeting) : null;

    private static bool IsRecordingFile(string path) => Path.IsPathFullyQualified(path)
        && RecordingExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private void OnRecordingDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false))
            return;

        e.Handled = true;
        e.Effects = !_closing && (e.AllowedEffects & DragDropEffects.Copy) != 0
            && e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] paths && paths.Any(IsRecordingFile)
            ? DragDropEffects.Copy : DragDropEffects.None;
        HighlightRecordingDrop(e.Effects == DragDropEffects.Copy);
    }

    private void OnRecordingDragLeave(object sender, DragEventArgs e) => HighlightRecordingDrop(false);

    private void HighlightRecordingDrop(bool active)
    {
        var opacity = active ? 1.0 : 0.0;
        if ((double)RecordingDropOutline.GetAnimationBaseValue(OpacityProperty) == opacity)
            return;

        var current = RecordingDropOutline.Opacity;
        RecordingDropOutline.Opacity = opacity;
        RecordingDropOutline.BeginAnimation(OpacityProperty, SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(current, opacity, TimeSpan.FromMilliseconds(130)) { FillBehavior = FillBehavior.Stop }
            : null);
    }

    private void OnRecordingDrop(object sender, DragEventArgs e)
    {
        HighlightRecordingDrop(false);
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false))
            return;

        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (_closing || (e.AllowedEffects & DragDropEffects.Copy) == 0
            || e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is not string[] paths)
            return;

        var recordings = paths.Where(IsRecordingFile).ToArray();
        if (recordings.Length == 0)
            return;

        e.Effects = DragDropEffects.Copy;
        _importNotice = recordings.Length == paths.Length ? null : "已跳过不支持的文件。";
        foreach (var path in recordings)
            QueueRecording(path, "");
    }

    private void OnImportRecording(object sender, RoutedEventArgs e)
    {
        if (_phase != Phase.Draft || _closing)
            return;

        var extensions = string.Join(';', RecordingExtensions.Select(extension => "*" + extension));
        var dialog = new OpenFileDialog { Title = "选择会议录音", Filter = $"录音文件|{extensions}" };
        if (dialog.ShowDialog(this) != true || _closing)
            return;

        _importNotice = null;
        QueueRecording(dialog.FileName, MeetingTitle.Text.Trim());
    }

    private void QueueRecording(string path, string title)
    {
        if (title.Length == 0)
        {
            title = Path.GetFileNameWithoutExtension(path).Trim();
            var limit = MeetingTitle.MaxLength;
            if (title.Length > limit)
                title = title[..(char.IsHighSurrogate(title[limit - 1]) ? limit - 1 : limit)];
        }

        var meeting = MeetingStore.Prepare(MeetingStore.Root, _settings.DocumentDirectory, title, DateTimeOffset.Now);
        QueueBackgroundMeeting(meeting, path);
    }

    private static bool NeedsKey(MeetingSnapshot snapshot, bool useExistingTranscript) =>
        (!useExistingTranscript && snapshot.Pending.Count > 0)
        || (snapshot.Transcript.Count > 0 && !snapshot.MinutesAreCurrent);

    private void QueueBackgroundMeeting(MeetingStore meeting, string? sourcePath = null, bool useExistingTranscript = false)
    {
        var job = new BackgroundMeeting(meeting, sourcePath, useExistingTranscript);
        _backgroundMeetings.Add(meeting, job);
        meeting.BackgroundError = null;
        meeting.BackgroundStatus = sourcePath is null ? "等待处理" : "等待导入";
        if (sourcePath is not null)
            _history.Insert(0, meeting);

        job.Work = ProcessBackgroundMeetingAsync(_backgroundQueue, job);
        _backgroundQueue = job.Work;
        if (_meeting == meeting)
            Render();
        else
            RenderBackgroundNote();
    }

    private async Task ProcessBackgroundMeetingAsync(Task previous, BackgroundMeeting job)
    {
        var meeting = job.Meeting;
        var cancellation = _backgroundCancellation.Token;
        var created = _createdDuringHistoryLoad;
        MeetingSnapshot? snapshot = null;
        string? error = null;
        try
        {
            await previous;
            cancellation.ThrowIfCancellationRequested();
            meeting.BackgroundStatus = job.SourcePath is null ? "正在读取会议记录" : "正在读取并分段录音文件";
            if (_meeting == meeting)
                RenderStatus();

            snapshot = await Task.Run(() =>
            {
                if (job.SourcePath is { } path)
                    meeting.ImportRecording(path, cancellation, id => created?.TryAdd(id, 0));
                meeting.EndInterrupted();
                return meeting.Read();
            });
            cancellation.ThrowIfCancellationRequested();
            if (snapshot.Complete)
                return;

            if (_meeting == meeting)
            {
                ApplySnapshot(snapshot);
                Render();
            }

            var needsKey = NeedsKey(snapshot, job.UseExistingTranscript);
            if (needsKey && _settings.ApiKey.Length == 0)
            {
                error = "请在设置中填写 DeepSeek API Key，然后继续处理。";
                return;
            }

            var api = needsKey ? new DeepSeekClient(_settings.ApiKey) : null;
            if (!job.UseExistingTranscript && snapshot.Pending.Count > 0)
            {
                job.Run = new TranscriptionRun(meeting, api!, cancellation, line => PostTranscript(meeting, line));
                foreach (var clip in snapshot.Pending)
                    job.Run.Enqueue(clip);
            }

            var result = await Task.Run(() => MeetingProcessing.FinishAsync(meeting, api, job.Run,
                stage => PostProcessingStatus(job, stage), cancellation, useExistingTranscript: job.UseExistingTranscript));
            snapshot = result.Snapshot;
            error = result.Error;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception failure) when (IsFileError(failure)
            || failure is InvalidDataException or COMException or InvalidOperationException or DllNotFoundException)
        {
            error = job.IsStored ? "会议处理未完成。请检查目录权限和磁盘空间后重试。"
                : failure is InvalidDataException ? failure.Message : "请检查录音文件能否正常播放。";
            if (job.IsStored)
            {
                try { snapshot = await Task.Run(meeting.Read); }
                catch (Exception readError) when (IsFileError(readError)) { }
            }
        }
        finally
        {
            FinishBackgroundMeeting(job, snapshot, error);
        }
    }

    private void FinishBackgroundMeeting(BackgroundMeeting job, MeetingSnapshot? snapshot, string? error, bool showMinutes = false)
    {
        var meeting = job.Meeting;
        _backgroundMeetings.Remove(meeting);
        if (_closing)
            return;

        if (!job.IsStored)
        {
            _importNotice = $"「{meeting.Info.Title}」导入失败。{error}";
            _history.Remove(meeting);
            if (_meeting == meeting)
                ShowDraft();
        }
        else
        {
            meeting.BackgroundError = error;
            meeting.BackgroundStatus = error is null ? null : "待继续处理";
            if (_meeting == meeting)
            {
                _error = error;
                if (snapshot is not null)
                    ApplySnapshot(snapshot);
                if ((showMinutes && WorkspaceTabs.SelectedItem == TranscriptTab && snapshot?.Minutes is not null)
                    || (job.UseExistingTranscript && error is null && snapshot?.MinutesAreCurrent == true))
                    WorkspaceTabs.SelectedItem = MinutesTab;
                Render();
            }
        }

        RenderBackgroundNote();
    }

    private void RenderBackgroundNote()
    {
        HistoryEmpty.Visibility = Visible(_history.Count == 0);
        var progress = _backgroundMeetings.Count == 0 ? null : $"后台处理 {_backgroundMeetings.Count} 场会议";
        BackgroundNote.Text = string.Join("\n", new[] { progress, _importNotice }.Where(text => text is not null));
        BackgroundNote.Visibility = Visible(BackgroundNote.Text.Length > 0);
    }
}
