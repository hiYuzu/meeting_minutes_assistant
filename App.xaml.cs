using System.ComponentModel;
using System.Diagnostics;
using System.IO;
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

        var settings = AppSettings.Load(out var settingsWarning);
        var floatingRecorder = new FloatingRecorderWindow();
        MainWindow = new MainWindow(floatingRecorder, settings, settingsWarning);
        floatingRecorder.Show();
        if (!string.IsNullOrWhiteSpace(settings.MeetingSoftwarePath))
            StartMeetingSoftware(floatingRecorder, settings.MeetingSoftwarePath);
    }

    private static void StartMeetingSoftware(Window owner, string path)
    {
        try
        {
            if (AppSettings.IsExecutablePath(path))
            {
                using var process = Process.Start(new ProcessStartInfo(path)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(path)!
                });
                return;
            }
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException) { }

        NoticeWindow.Inform(owner, "会议软件启动失败", "请在「设置」中检查会议软件程序路径。");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }
}
