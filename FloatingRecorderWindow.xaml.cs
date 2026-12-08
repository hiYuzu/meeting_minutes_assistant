using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MeetingMinutesAssistant;

public partial class FloatingRecorderWindow : Window
{
    private readonly Border[] _waveBars;
    private readonly double[] _levels;
    private bool _isRecording;
    private bool _isBusy;
    private bool _isPaused;

    public FloatingRecorderWindow()
    {
        InitializeComponent();
        _waveBars = [WaveBarOne, WaveBarTwo, WaveBarThree, WaveBarFour, WaveBarFive];
        _levels = new double[_waveBars.Length];
        foreach (var bar in _waveBars)
            bar.RenderTransform = new ScaleTransform();

        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - Width - 108);
        Top = area.Top + 72;
    }

    public event EventHandler? ToggleRecordingRequested;
    public event EventHandler? TogglePauseRequested;
    public event EventHandler? OpenMainWindowRequested;
    public event EventHandler? ExitRequested;

    public void UpdateState(bool isRecording, bool isBusy, bool isPaused, bool canTogglePause, double level)
    {
        PauseMenuItem.Visibility = isRecording ? Visibility.Visible : Visibility.Collapsed;
        PauseMenuItem.IsEnabled = !isBusy && canTogglePause;
        PauseMenuItem.Header = isPaused ? "继续录音" : "暂停录音";
        if (isRecording != _isRecording || isBusy != _isBusy || isPaused != _isPaused)
        {
            if (!isRecording || isPaused)
            {
                Array.Clear(_levels);
                RenderWaveform();
            }

            _isRecording = isRecording;
            _isBusy = isBusy;
            _isPaused = isPaused;
            RecordingButton.IsEnabled = !isBusy;
            AutomationProperties.SetName(RecordingButton, isBusy ? "正在处理录音" : isRecording ? "停止录音" : "开始录音");
            UpdateHover();
        }

        if (!isRecording || isPaused)
            return;

        Array.Copy(_levels, 1, _levels, 0, _levels.Length - 1);
        _levels[^1] = Math.Clamp(level, 0, 1);
        RenderWaveform();
    }

    private void RenderWaveform()
    {
        for (var index = 0; index < _waveBars.Length; index++)
        {
            var bar = _waveBars[index];
            var scale = (ScaleTransform)bar.RenderTransform;
            var target = 1 + 12 * Math.Sqrt(_levels[index]) / bar.Height;
            if ((double)scale.GetAnimationBaseValue(ScaleTransform.ScaleYProperty) == target)
                continue;

            var current = scale.ScaleY;
            scale.ScaleY = target;
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Transition(current, target, 140));
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(KeepForegroundWindow);
    }

    private static IntPtr KeepForegroundWindow(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int mouseActivate = 0x0021;
        const int doNotActivate = 3;
        if (message != mouseActivate)
            return IntPtr.Zero;

        handled = true;
        return new IntPtr(doNotActivate);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Chrome.BeginAnimation(OpacityProperty, Transition(0.6, 1, 180));
        UpdateHover();
    }

    private void OnHoverChanged(object sender, MouseEventArgs e) => UpdateHover();

    private void UpdateHover()
    {
        var isHovering = Chrome.IsMouseOver;
        var showAction = RecordingButton.IsMouseOver && !_isBusy;
        FadeTo(GlassHighlight, isHovering);
        FadeTo(MicrophoneIcon, !_isRecording && !_isBusy && !showAction);
        FadeTo(Waveform, _isRecording && !_isPaused && !showAction);
        FadeTo(PausedIcon, _isPaused && !showAction);
        FadeTo(ProcessingIcon, _isBusy && !_isRecording);
        FadeTo(RecordIcon, !_isRecording && showAction);
        FadeTo(StopIcon, _isRecording && showAction);
        FadeTo(StartHighlight, !_isRecording && showAction);
        FadeTo(StopHighlight, _isRecording && showAction);
    }

    private static void FadeTo(UIElement element, bool visible)
    {
        var target = visible ? 1d : 0d;
        if ((double)element.GetAnimationBaseValue(OpacityProperty) == target)
            return;

        var current = element.Opacity;
        element.Opacity = target;
        element.BeginAnimation(OpacityProperty, Transition(current, target, 135));
    }

    private static DoubleAnimation? Transition(double from, double to, int milliseconds) =>
        SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
            {
                DecelerationRatio = 0.75,
                FillBehavior = FillBehavior.Stop
            }
            : null;

    private void OnDragHandlePressed(object sender, MouseButtonEventArgs e)
    {
        DragMove();
        e.Handled = true;
    }

    private void OnToggleRecording(object sender, RoutedEventArgs e) => ToggleRecordingRequested?.Invoke(this, EventArgs.Empty);

    private void OnTogglePause(object sender, RoutedEventArgs e) => TogglePauseRequested?.Invoke(this, EventArgs.Empty);

    private void OnOpenMainWindow(object sender, RoutedEventArgs e) => OpenMainWindowRequested?.Invoke(this, EventArgs.Empty);

    private void OnExit(object sender, RoutedEventArgs e) => ExitRequested?.Invoke(this, EventArgs.Empty);
}
