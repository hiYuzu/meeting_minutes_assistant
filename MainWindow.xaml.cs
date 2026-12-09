using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MeetingMinutesAssistant;

public partial class MainWindow : Window
{
    private enum Phase { Draft, Recording, History }

    private readonly ObservableCollection<MeetingStore> _history = [];
    private readonly ObservableCollection<TranscriptLine> _transcript = [];
    private readonly DispatcherTimer _timer;
    private readonly FloatingRecorderWindow _floatingRecorder;
    private AppSettings _settings;
    private string? _settingsWarning;
    private string? _error;
    private Phase _phase;
    private Phase _renderedPhase;
    private MeetingStore? _meeting;
    private MeetingStore? _renderedMeeting;
    private MeetingSnapshot? _snapshot;
    private IReadOnlyList<LiveSummarySection> _liveSummaries = [];
    private AudioRecorder? _recorder;
    private TranscriptionRun? _run;
    private LiveSummaryRun? _liveSummary;
    private DeepSeekClient? _api;
    private CancellationTokenSource? _cancellation;
    private bool _selectingHistory;
    private bool _startingRecording;
    private bool _stoppingRecording;
    private bool _pausingRecording;
    private bool _exitRequested;
    private bool _closing;
    private bool _allowClose;
    private bool _windowClosed;
    private ConcurrentDictionary<string, byte>? _createdDuringHistoryLoad = new(StringComparer.OrdinalIgnoreCase);

    internal MainWindow(FloatingRecorderWindow floatingRecorder, AppSettings settings, string? settingsWarning)
    {
        InitializeComponent();
        _floatingRecorder = floatingRecorder;
        _floatingRecorder.ToggleRecordingRequested += OnFloatingRecordingToggle;
        _floatingRecorder.TogglePauseRequested += (_, _) => ToggleRecordingPause();
        _floatingRecorder.OpenMainWindowRequested += (_, _) => ShowMainWindow();
        _floatingRecorder.ExitRequested += (_, _) => RequestExit();
        _settings = settings;
        _settingsWarning = settingsWarning;
        HistoryList.ItemsSource = _history;
        TranscriptList.ItemsSource = _transcript;
        HistoryEmpty.Text = "正在加载会议记录…";
        InitializeDeviceChoices();
        _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(170)
        };
        _timer.Tick += OnTick;
        ContentRendered += OnFirstContentRendered;
        Closed += (_, _) =>
        {
            _windowClosed = true;
            _timer.Stop();
            _backgroundCancellation.Dispose();
        };
        Render();
        _ = LoadHistoryAsync();
    }

    private bool Busy => _phase == Phase.Recording;

    private void OnFirstContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstContentRendered;
        Activated += (_, _) =>
        {
            if (_phase == Phase.Draft)
                _ = RefreshDefaultDevicesAsync();
        };
        _ = RefreshDefaultDevicesAsync();
    }

    private async Task LoadHistoryAsync()
    {
        try
        {
            var created = _createdDuringHistoryLoad;
            var meetings = await Task.Run(() =>
                MeetingStore.OpenHistory(MeetingStore.Root, created is null ? null : created.ContainsKey));
            if (_windowClosed)
                return;

            foreach (var meeting in meetings)
                _history.Add(meeting);
            HistoryEmpty.Text = "暂无会议";
        }
        catch (Exception error) when (IsFileError(error))
        {
            if (!_windowClosed)
                HistoryEmpty.Text = "会议记录无法读取";
        }
        finally
        {
            _createdDuringHistoryLoad = null;
            if (!_windowClosed)
                HistoryEmpty.Visibility = Visible(_history.Count == 0);
        }
    }

    private void OnNewMeeting(object sender, RoutedEventArgs e)
    {
        if (Busy)
            return;
        ShowDraft();
    }

    private void ShowDraft(bool focusTitle = true)
    {
        var previousTab = WorkspaceTabs.SelectedItem;
        _phase = Phase.Draft;
        _meeting = null;
        _snapshot = null;
        _error = null;
        SelectHistory(null);
        MeetingTitle.Clear();
        _transcript.Clear();
        SetLiveSummaries([]);
        WorkspaceTabs.SelectedItem = TranscriptTab;
        DeviceExpander.IsExpanded = false;
        _ = RefreshDefaultDevicesAsync();
        Render();
        ResetWorkspaceScroll();
        if (ReferenceEquals(previousTab, TranscriptTab))
            RevealWorkspace();
        if (focusTitle)
            MeetingTitle.Focus();
    }

    private void OnHistorySelected(object sender, SelectionChangedEventArgs e)
    {
        if (_selectingHistory || Busy || HistoryList.SelectedItem is not MeetingStore selected)
            return;
        ShowMeeting(selected);
    }

    private void ShowMeeting(MeetingStore selected, bool selectTab = true)
    {
        var previousTab = WorkspaceTabs.SelectedItem;
        _phase = Phase.History;
        _meeting = selected;
        _snapshot = null;
        _error = selected.BackgroundError;
        _transcript.Clear();
        SetLiveSummaries([]);
        if (SelectedBackgroundMeeting is not { IsStored: false })
        {
            try { ApplySnapshot(selected.Read()); }
            catch (Exception error) when (IsFileError(error))
            {
                _error = "这场会议无法读取，请检查本机会议数据目录的访问权限。";
            }
        }

        if (selectTab)
            WorkspaceTabs.SelectedItem = _snapshot?.Minutes is null ? TranscriptTab : MinutesTab;
        Render();
        if (selectTab)
        {
            ResetWorkspaceScroll();
            if (ReferenceEquals(previousTab, WorkspaceTabs.SelectedItem))
                RevealWorkspace();
        }
    }

    private void OnRenameMeeting(object sender, RoutedEventArgs e)
    {
        if (_phase != Phase.History || _meeting is not { } meeting || SelectedBackgroundMeeting is not null)
            return;

        var dialog = new RenameMeetingWindow(meeting.Info.Title) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            meeting.Rename(dialog.MeetingName);
            ShowMeeting(meeting, selectTab: false);
        }
        catch (Exception error) when (IsFileError(error))
        {
            NoticeWindow.Inform(this, Title, "会议重命名失败。请确认新文件名可用，并关闭对应的 Word 文档后重试。");
        }
    }

    private void OnDeleteMeeting(object sender, RoutedEventArgs e)
    {
        if (_phase != Phase.History || _meeting is not { } meeting || SelectedBackgroundMeeting is not null)
            return;

        if (!NoticeWindow.Confirm(this, "删除会议",
            $"删除「{meeting.Info.Title}」？本机保存的录音、转写、总结和 Word 文档将一并删除。",
            "删除", destructive: true))
            return;

        try { meeting.Delete(); }
        catch (Exception error) when (IsFileError(error))
        {
            ShowMeeting(meeting, selectTab: false);
            NoticeWindow.Inform(this, Title, "会议删除未完成。请关闭对应的 Word 文档和录音，检查目录权限后重试。");
            return;
        }

        var index = _history.IndexOf(meeting);
        _history.Remove(meeting);
        if (_history.Count == 0)
        {
            ShowDraft();
            return;
        }

        var next = _history[Math.Min(index, _history.Count - 1)];
        SelectHistory(next);
        ShowMeeting(next);
    }

    private async void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        switch (_phase)
        {
            case Phase.Draft:
                await StartAsync();
                break;
            case Phase.Recording:
                StopRecording();
                break;
            case Phase.History:
                ContinueMeeting();
                break;
        }
    }

    private void ShowMainWindow()
    {
        if (_closing || _exitRequested)
            return;
        if (!IsVisible)
        {
            Reveal(WindowSurface, 0.78);
            Show();
        }
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private async void OnFloatingRecordingToggle(object? sender, EventArgs e)
    {
        if (_closing || _exitRequested || _startingRecording || _stoppingRecording)
            return;
        if (_phase == Phase.Recording)
        {
            StopRecording();
            return;
        }

        if (_phase == Phase.History)
            ShowDraft(focusTitle: false);
        await StartAsync(fromFloatingRecorder: true);
    }

    private async Task StartAsync(bool fromFloatingRecorder = false)
    {
        if (_startingRecording || _stoppingRecording || _closing || _phase != Phase.Draft)
            return;

        _startingRecording = true;
        RenderFloatingRecorder();
        AudioRecorder? recorder = null;
        TranscriptionRun? run = null;
        LiveSummaryRun? liveSummary = null;
        try
        {
            if (fromFloatingRecorder && _settings.ApiKey.Length == 0)
                ShowMainWindow();
            if (!EnsureKey())
                return;

            var playback = SelectedDevice(PlaybackDevice)?.Id;
            var microphone = SelectedDevice(MicrophoneDevice)?.Id;
            recorder = new AudioRecorder(playback, microphone, clip =>
            {
                liveSummary?.AddClip(clip.Id);
                run!.Record(clip);
            }, _settings.LiveSummaryEnabled ? endMs => liveSummary!.Cut(endMs) : null);
            RememberAcquiredDefaults(recorder);
            Directory.CreateDirectory(_settings.DocumentDirectory);
            var meeting = MeetingStore.Create(MeetingStore.Root, _settings.DocumentDirectory, MeetingTitle.Text,
                DateTimeOffset.Now, id => _createdDuringHistoryLoad?.TryAdd(id, 0));
            _api = new DeepSeekClient(_settings.ApiKey);
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(_backgroundCancellation.Token);
            if (_settings.LiveSummaryEnabled)
                liveSummary = new LiveSummaryRun(meeting, _api, () => recorder.ElapsedMs,
                    sections => PostLiveSummaries(meeting, sections), _cancellation.Token);
            run = new TranscriptionRun(meeting, _api, _cancellation.Token, line =>
            {
                liveSummary?.Accept(line);
                PostTranscript(meeting, line);
            }, notice => PostRecordingFault(meeting, notice), retryWhileRecording: true);
            recorder.Faulted += notice => PostRecordingFault(meeting, notice);
            _meeting = meeting;
            _run = run;
            _liveSummary = liveSummary;
            _recorder = recorder;
            _phase = Phase.Recording;
            _error = null;
            _history.Insert(0, meeting);
            SelectHistory(meeting);
            WorkspaceTabs.SelectedItem = TranscriptTab;
            recorder.Start(_settings.SaveRecording ? meeting.RecordingPath : null);
            Render();
        }
        catch (Exception error) when (IsFileError(error) || error is InvalidOperationException or COMException)
        {
            if (_phase == Phase.Recording)
            {
                if (fromFloatingRecorder)
                    ShowMainWindow();
                StopRecording(error.Message);
                return;
            }

            if (recorder is not null)
                await recorder.StopAsync();
            _error = error is InvalidOperationException ? error.Message
                : "录音无法启动，请检查 Windows 音频设备及纪要目录的访问权限。";
            Render();
            if (fromFloatingRecorder)
                ShowMainWindow();
        }
        finally
        {
            _startingRecording = false;
            RenderFloatingRecorder();
        }
    }

    private void OnPauseClick(object sender, RoutedEventArgs e) => ToggleRecordingPause();

    private async void ToggleRecordingPause()
    {
        if (_pausingRecording || _closing || _phase != Phase.Recording || _recorder is not { } recorder)
            return;

        try
        {
            if (recorder.IsPaused)
            {
                recorder.Resume();
            }
            else
            {
                _pausingRecording = true;
                var pause = recorder.PauseAsync();
                Render();
                await pause;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            if (_recorder == recorder)
                StopRecording(error.Message);
        }
        finally
        {
            if (_recorder == recorder)
            {
                _pausingRecording = false;
                Render();
            }
        }
    }

    private void StopRecording(string? notice = null)
    {
        if (_phase != Phase.Recording)
            return;

        var meeting = _meeting!;
        var job = new BackgroundMeeting(meeting, null, useExistingTranscript: false) { Run = _run };
        _backgroundMeetings.Add(meeting, job);
        meeting.BackgroundStatus = "正在结束录音";
        job.Work = FinishRecordingAsync(job, DateTimeOffset.Now, notice);
    }

    private void OnGeneratePartialMinutes(object sender, RoutedEventArgs e)
    {
        if (_snapshot?.CanGeneratePartialMinutes == true)
            ContinueMeeting(useExistingTranscript: true);
    }

    private void ContinueMeeting(bool useExistingTranscript = false)
    {
        if (_closing || _meeting is not { } meeting || SelectedBackgroundMeeting is not null)
            return;
        if (_snapshot is { } snapshot && NeedsKey(snapshot, useExistingTranscript) && !EnsureKey())
            return;

        _error = null;
        QueueBackgroundMeeting(meeting, useExistingTranscript: useExistingTranscript);
    }

    private async Task FinishRecordingAsync(BackgroundMeeting job, DateTimeOffset end, string? notice)
    {
        var meeting = job.Meeting;
        var recorder = _recorder!;
        var run = job.Run!;
        var liveSummary = _liveSummary;
        var api = _api!;
        using var cancellation = _cancellation!;
        _stoppingRecording = true;
        _pausingRecording = false;
        _recorder = null;
        _run = null;
        _liveSummary = null;
        _api = null;
        _cancellation = null;
        _phase = Phase.History;
        Render();

        MeetingSnapshot? snapshot = null;
        string? error = null;
        try
        {
            try
            {
                await Task.WhenAll(recorder.StopAsync(), liveSummary?.StopAsync() ?? Task.CompletedTask);
                await Task.Run(() =>
                {
                    var recordingNotice = string.Join(" ", new[] { notice ?? run.RecordingError, recorder.ArchiveError }.OfType<string>());
                    meeting.End(end, recordingNotice.Length == 0 ? null : recordingNotice, recorder.ElapsedMs);
                });
            }
            finally
            {
                _stoppingRecording = false;
                if (!_closing)
                    Render();
            }

            var result = await Task.Run(() => MeetingProcessing.FinishAsync(meeting, api, run,
                stage => PostProcessingStatus(job, stage), cancellation.Token));
            snapshot = result.Snapshot;
            error = result.Error;
        }
        catch (Exception failure) when (IsFileError(failure) || failure is COMException or InvalidOperationException)
        {
            error = "会议处理未完成。请检查音频设备、磁盘空间和目录权限后重试。";
            cancellation.Cancel();
            await run.CompleteAsync();
            try { snapshot = await Task.Run(meeting.Read); }
            catch (Exception readError) when (IsFileError(readError)) { }
        }
        finally
        {
            FinishBackgroundMeeting(job, snapshot, error, showMinutes: true);
        }
    }

    private void PostTranscript(MeetingStore meeting, TranscriptLine line) => Dispatcher.BeginInvoke(new Action(() =>
    {
        var background = _backgroundMeetings.ContainsKey(meeting);
        if (_meeting != meeting || (!Busy && !background))
            return;
        var index = _transcript.Count;
        while (index > 0 && Compare(_transcript[index - 1].Id, line.Id) > 0)
            index--;
        if (index > 0 && _transcript[index - 1].Id == line.Id)
        {
            if (line.Text.Length == 0)
                _transcript.RemoveAt(index - 1);
            else if (_transcript[index - 1] != line)
                _transcript[index - 1] = line;
            EmptyTranscript.Visibility = Visible(_transcript.Count == 0);
            return;
        }
        if (line.Text.Length == 0)
            return;
        _transcript.Insert(index, line);
        EmptyTranscript.Visibility = Visibility.Collapsed;
        if (!background && index == _transcript.Count - 1 && WorkspaceTabs.SelectedItem == TranscriptTab)
            TranscriptList.ScrollIntoView(line);
    }), DispatcherPriority.Background);

    private void PostLiveSummaries(MeetingStore meeting, LiveSummarySection[] sections) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_meeting != meeting || (!Busy && !_backgroundMeetings.ContainsKey(meeting)))
            return;
        SetLiveSummaries(sections);
        RenderLiveSummary();
    }), DispatcherPriority.Background);

    private void PostRecordingFault(MeetingStore meeting, string notice) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_meeting == meeting && _phase == Phase.Recording)
            StopRecording(notice);
    }));

    private void PostProcessingStatus(BackgroundMeeting job, string stage) => Dispatcher.BeginInvoke(new Action(() =>
    {
        var meeting = job.Meeting;
        if (_backgroundMeetings.GetValueOrDefault(meeting) != job)
            return;
        meeting.BackgroundStatus = stage;
        if (_meeting == meeting)
            RenderStatus();
    }), DispatcherPriority.Background);

    private static int Compare(ClipId left, ClipId right)
    {
        var byTime = left.StartMs.CompareTo(right.StartMs);
        var byTrack = left.Track.CompareTo(right.Track);
        return byTime != 0 ? byTime : byTrack != 0 ? byTrack : left.EndMs.CompareTo(right.EndMs);
    }

    private void ApplySnapshot(MeetingSnapshot snapshot)
    {
        _snapshot = snapshot;
        if (!_transcript.SequenceEqual(snapshot.Transcript.Take(_transcript.Count)))
            _transcript.Clear();
        for (var i = _transcript.Count; i < snapshot.Transcript.Count; i++)
            _transcript.Add(snapshot.Transcript[i]);
        SetLiveSummaries(snapshot.LiveSummaries);
    }

    private void ResetWorkspaceScroll()
    {
        TranscriptList.ApplyTemplate();
        if (TranscriptList.Template.FindName("PART_ScrollViewer", TranscriptList) is ScrollViewer scroll)
            scroll.ScrollToTop();
        LiveSummaryScroll.ScrollToTop();
        MinutesScroll.ScrollToTop();
    }

    private void OnWorkspaceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, WorkspaceTabs))
            RevealWorkspace();
    }

    private void RevealWorkspace()
    {
        if (IsVisible && WorkspaceTabs.IsLoaded
            && WorkspaceTabs.Template?.FindName("PART_SelectedContentHost", WorkspaceTabs) is ContentPresenter content)
            Reveal(content);
    }

    private static void Reveal(FrameworkElement element, double from = 0.66)
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;

        var duration = TimeSpan.FromMilliseconds(175);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(from, 1, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });
        if (element.RenderTransform is TranslateTransform offset)
        {
            if (offset.IsFrozen)
                element.RenderTransform = offset = offset.Clone();
            offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(5, 0, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
        }
    }

    private void SelectHistory(MeetingStore? meeting)
    {
        _selectingHistory = true;
        HistoryList.SelectedItem = meeting;
        _selectingHistory = false;
    }

    private void Render()
    {
        var draft = _phase == Phase.Draft;
        var recording = _phase == Phase.Recording;
        var paused = recording && _recorder?.IsPaused == true;
        var background = SelectedBackgroundMeeting;
        var processing = background is not null;
        var history = _phase == Phase.History;
        var complete = _snapshot?.Complete == true;
        var document = history && !processing && _meeting is not null && File.Exists(_meeting.Info.DocumentPath);

        HistoryActions.Visibility = Visible(history && _meeting is not null && background is null);
        NewButton.IsEnabled = SettingsButton.IsEnabled = HistoryList.IsEnabled = !Busy;
        if (Busy || background is not null)
            _timer.Start();
        else
            _timer.Stop();

        TitleEntry.Visibility = Visible(draft);
        AudioPanel.Visibility = Visible(draft || recording);
        DeviceExpander.Visibility = Visible(draft);
        if (!draft)
            DeviceExpander.IsExpanded = false;
        RefreshDeviceSummary();
        RecordingBadge.Visibility = Visible(recording);
        RecordingBadge.Background = Brush(paused ? "BlueLight" : "RedLight");
        RecordingDot.Fill = RecordingBadgeText.Foreground = Brush(paused ? "Blue" : "Red");
        RecordingBadgeText.Text = paused ? "已暂停" : "录音中";
        ClockText.Visibility = PlaybackMeter.Visibility = MicrophoneMeter.Visibility = Visible(recording);
        ClockText.Text = ClipId.FormatTime(recording ? _recorder!.ElapsedMs : 0);
        if (!recording || paused)
            PlaybackMeter.Value = MicrophoneMeter.Value = 0;
        PageTitle.Text = _meeting?.Info.Title ?? "新会议";
        MeetingMetadata.Visibility = Visible(_meeting is not null);
        StartLabel.Text = _meeting?.Info.StartLabel ?? "";
        if (_meeting?.Info.ImportedDurationMs is not null || background?.SourcePath is not null)
            StartLabel.Text = "导入于 " + StartLabel.Text;
        var duration = history ? _meeting?.Info.DurationMs : null;
        MeetingDuration.Visibility = Visible(duration is not null);
        DurationLabel.Text = duration is { } durationMs ? FormatStageTime(durationMs) : "";

        PrimaryButton.Content = draft ? "开始录音"
            : recording ? "结束并生成" : "继续处理";
        PrimaryButton.Style = (Style)FindResource(recording ? "StopButton" : "PrimaryButton");
        PrimaryButton.IsEnabled = !processing && (!draft || !_stoppingRecording);
        PrimaryButton.Visibility = Visible(!processing && (!history || !complete));
        PartialMinutesButton.Visibility = Visible(history && !processing && _snapshot?.CanGeneratePartialMinutes == true);
        ImportButton.Visibility = Visible(draft);
        PauseButton.Visibility = Visible(recording);
        PauseButton.Content = paused ? "继续录音" : "暂停录音";
        PauseButton.IsEnabled = !_pausingRecording;
        StageText.Visibility = Visible(processing);
        OpenRecordingButton.Visibility = Visible(history && _meeting is not null && File.Exists(_meeting.RecordingPath));
        OpenDocumentButton.Visibility = Visible(document);
        OpenDocumentButton.Margin = new Thickness(0, 0, complete ? 0 : 8, 0);
        DocumentDetails.Visibility = Visible(history && !processing);
        DocumentText.Text = document ? Path.GetFileName(_meeting!.Info.DocumentPath) : "Word 文档待保存";
        BadgeText.Text = complete ? "纪要已保存" : _snapshot?.Minutes?.IsPartial == true ? "部分纪要" : "待处理";
        BadgeText.Foreground = Brush(complete ? "Ink" : "Blue");
        StatusBadge.Background = Brush(complete ? "GreenLight" : "BlueLight");
        StatusIcon.Stroke = Brush(complete ? "Green" : "Blue");
        StatusIcon.Data = (Geometry)FindResource(complete ? "SavedDocumentIcon" : "DocumentIcon");

        var timing = _snapshot?.Timing;
        var transcriptionTime = timing?.TranscriptionMs is { } transcriptionMs
            ? $"转写等待 {FormatStageTime(transcriptionMs)}" : null;
        var summaryTime = timing?.SummaryMs is { } summaryMs
            ? $"生成纪要 {FormatStageTime(summaryMs)}" : null;
        TimingText.Text = string.Join("　", new[] { transcriptionTime, summaryTime }.Where(value => value is not null));
        TimingText.Visibility = Visible(TimingText.Text.Length > 0);

        EmptyTranscript.Visibility = Visible(_transcript.Count == 0);
        TranscriptHint.Text = draft || recording || processing ? ""
            : _snapshot?.Pending.Count > 0 ? "音频等待转写。" : "未识别到发言。";
        TranscriptHint.Visibility = Visible(TranscriptHint.Text.Length > 0);
        EmptyMinutes.Visibility = Visible(_snapshot?.Minutes is null);
        MinutesHint.Text = processing ? "纪要等待生成。" : history
            ? _transcript.Count > 0 || _snapshot?.Pending.Count > 0 ? "纪要等待生成。" : "暂无可总结的转写。"
            : "录音结束或导入后自动生成会议纪要。";
        MinutesSections.ItemsSource = _snapshot?.Minutes?.Sections().Select(section =>
        {
            var lines = section.Lines.Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
            return section with { Lines = lines.Length == 0 ? ["未记录"] : lines };
        }).ToArray();
        RenderBackgroundNote();
        RenderStatus();
        RenderLiveSummary();
        RenderFloatingRecorder();

        if (IsVisible && (_renderedPhase != _phase || !ReferenceEquals(_renderedMeeting, _meeting)))
        {
            Reveal(MeetingHeading);
            Reveal(RecordingControls, 0.83);
        }
        _renderedPhase = _phase;
        _renderedMeeting = _meeting;
    }

    private void RenderFloatingRecorder(double level = 0) => _floatingRecorder.UpdateState(
        _phase == Phase.Recording, _closing || _startingRecording || _stoppingRecording,
        _phase == Phase.Recording && _recorder?.IsPaused == true, !_pausingRecording, level);

    private static string FormatStageTime(long milliseconds) => milliseconds >= 60_000
        ? $"{milliseconds / 60_000} 分 {milliseconds / 1000 % 60} 秒"
        : $"{milliseconds / 1000.0:0.#} 秒";

    private void OnTick(object? sender, EventArgs e)
    {
        if (_phase == Phase.Recording && _recorder is { } recorder)
        {
            ClockText.Text = ClipId.FormatTime(recorder.ElapsedMs);
            PlaybackMeter.Value = recorder.PlaybackLevel;
            MicrophoneMeter.Value = recorder.MicrophoneLevel;
            RenderFloatingRecorder(Math.Max(PlaybackMeter.Value, MicrophoneMeter.Value));
        }
        if (Busy || SelectedBackgroundMeeting is not null)
            RenderStatus();
        if (_liveSummary is not null)
            RenderLiveSummary();
    }

    private void RenderStatus()
    {
        var background = SelectedBackgroundMeeting;
        var run = _run ?? background?.Run;
        var pending = run?.Pending ?? _snapshot?.Pending.Count ?? 0;
        var error = _error ?? run?.Error ?? _recorder?.ArchiveError ?? _meeting?.Info.RecordingNotice;
        if (background is not null)
        {
            var stage = background.Meeting.BackgroundStatus switch
            {
                MeetingProcessing.TranscribingStatus when pending > 0 => $"正在转写剩余 {pending} 段录音",
                MeetingProcessing.TranscribingStatus => "正在核对转写结果",
                MeetingProcessing.SummarizingStatus => "正在生成纪要",
                MeetingProcessing.SavingStatus => "正在保存 Word 文档",
                var status => status ?? ""
            };
            if (StageText.Text != stage)
                StageText.Text = stage;
        }

        var detail = _phase switch
        {
            Phase.Draft when _stoppingRecording => "正在结束上一场录音。",
            Phase.Draft => _settingsWarning ?? (_settings.ApiKey.Length == 0 ? "请在设置中添加 DeepSeek API Key。" : ""),
            Phase.Recording when _run?.Error is not null => _recorder?.IsPaused == true
                ? "录音已暂停，未转写的音频会保存在本机。" : "录音仍在继续，未转写的音频会保存在本机。",
            Phase.Recording when pending > 0 => $"{pending} 段音频等待转写",
            Phase.History when background is null && pending > 0 => $"{pending} 段音频已保存在本机，等待转写。",
            _ => ""
        };
        var text = string.Join(" ", new[] { error, detail }.Where(part => !string.IsNullOrEmpty(part)));
        if (StatusNote.Text != text)
            StatusNote.Text = text;
        StatusNote.Visibility = Visible(text.Length > 0);
        StatusNote.Foreground = Brush(error is null ? "Muted" : "Red");
    }

    private void SetLiveSummaries(IReadOnlyList<LiveSummarySection> sections)
    {
        _liveSummaries = sections;
        LiveSummaryItems.ItemsSource = sections;
    }

    private void RenderLiveSummary()
    {
        var hasSummary = _liveSummaries.Count > 0;
        var show = _settings.LiveSummaryEnabled || hasSummary;
        if (!show && WorkspaceTabs.SelectedItem == LiveSummaryTab)
            WorkspaceTabs.SelectedItem = TranscriptTab;
        LiveSummaryTab.Visibility = Visible(show);
        LiveSummaryTab.IsEnabled = show;

        var error = _liveSummary?.Error;
        var note = error ?? (_phase switch
        {
            Phase.Draft => "开始录音后随转写进度更新。",
            Phase.Recording => hasSummary ? "阶段总结会随转写和上下文修订。" : "等待可总结的转写。",
            _ => hasSummary ? "" : "暂无实时总结。"
        });
        if (LiveSummaryNote.Text != note)
            LiveSummaryNote.Text = note;
        LiveSummaryNote.Visibility = Visible(note.Length > 0);
        LiveSummaryNote.Foreground = Brush(error is null ? "Muted" : "Red");
    }

    private void OnSettings(object sender, RoutedEventArgs e) => EditSettings();

    private void EditSettings()
    {
        var settings = new SettingsWindow(_settings) { Owner = this };
        if (settings.ShowDialog() != true)
            return;
        _settings = settings.Settings;
        _settingsWarning = null;
        if (_phase == Phase.Draft)
            _error = null;
        RenderStatus();
        RenderLiveSummary();
    }

    private bool EnsureKey()
    {
        if (_settings.ApiKey.Length == 0)
            EditSettings();
        return _settings.ApiKey.Length > 0;
    }

    private void OnOpenDocument(object sender, RoutedEventArgs e)
    {
        if (_meeting is not null)
            OpenPath(_meeting.Info.DocumentPath, "无法打开文档。请检查文件是否存在，以及系统是否安装了 Word 或兼容软件。");
    }

    private void OnOpenRecording(object sender, RoutedEventArgs e)
    {
        if (_meeting is not null)
            OpenPath(_meeting.RecordingPath, "无法打开录音。请检查文件是否存在，以及系统是否安装了 WAV 播放软件。");
    }

    private void OnOpenDirectory(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_settings.DocumentDirectory);
            OpenPath(_settings.DocumentDirectory, "无法打开纪要目录。");
        }
        catch (Exception error) when (IsFileError(error))
        {
            NoticeWindow.Inform(this, Title, "无法创建纪要目录，请在设置中检查路径和权限。");
        }
    }

    private void OpenPath(string path, string failure)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException)
        {
            NoticeWindow.Inform(this, Title, failure);
        }
    }

    private void RequestExit()
    {
        if (_closing || _exitRequested || _startingRecording)
            return;
        if (Busy || _backgroundMeetings.Count > 0)
            ShowMainWindow();
        _exitRequested = true;
        try { Close(); }
        finally { _exitRequested = false; }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_exitRequested && !_allowClose)
        {
            e.Cancel = true;
            _ = Dispatcher.BeginInvoke(new Action(Hide));
            return;
        }
        if (_allowClose || (!Busy && _backgroundMeetings.Count == 0))
            return;

        e.Cancel = true;
        var message = "将已保存的音频和转写暂存后退出？下次可在会议记录中继续处理。";
        if (_backgroundMeetings.Values.Any(job => !job.IsStored))
            message += "\n尚未读入的录音文件需要重新导入。";
        if (_closing || !NoticeWindow.Confirm(this, Title, message, "暂存并退出"))
            return;

        _closing = true;
        IsEnabled = false;
        RenderFloatingRecorder();
        _backgroundCancellation.Cancel();
        if (_phase == Phase.Recording)
            StopRecording();
        await Task.WhenAll(_backgroundMeetings.Values.Select(job => job.Work));
        _allowClose = true;
        _ = Dispatcher.BeginInvoke(new Action(Close));
    }

    private Brush Brush(string key) => (Brush)FindResource(key);
    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException;
}
