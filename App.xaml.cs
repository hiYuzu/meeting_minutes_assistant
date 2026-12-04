using System.Windows;

namespace MeetingMinutesAssistant;

public partial class App : Application
{
    private Mutex? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instance = new Mutex(false, @"Local\MeetingMinutesAssistant", out var first);
        if (!first)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            NoticeWindow.Inform(null, "会议纪要助手", "会议纪要助手已打开。", warning: false);
            Shutdown();
            return;
        }

        var floatingRecorder = new FloatingRecorderWindow();
        MainWindow = new MainWindow(floatingRecorder);
        floatingRecorder.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }
}
