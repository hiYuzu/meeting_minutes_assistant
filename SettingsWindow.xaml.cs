using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace MeetingMinutesAssistant;

public partial class SettingsWindow : Window
{
    internal AppSettings Settings { get; private set; }

    internal SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        Settings = settings;
        ApiKeyBox.Password = settings.ApiKey;
        DocumentDirectory.Text = settings.DocumentDirectory;
        MeetingSoftwarePath.Text = settings.MeetingSoftwarePath ?? "";
        SaveRecording.IsChecked = settings.SaveRecording;
        LiveSummaryEnabled.IsChecked = settings.LiveSummaryEnabled;
        Loaded += (_, _) => ApiKeyBox.Focus();
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择会议纪要保存目录" };
        var directory = Environment.ExpandEnvironmentVariables(DocumentDirectory.Text.Trim());
        if (Directory.Exists(directory))
            dialog.InitialDirectory = directory;
        if (dialog.ShowDialog(this) == true)
            DocumentDirectory.Text = dialog.FolderName;
    }

    private void OnBrowseMeetingSoftware(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择会议软件程序", Filter = "应用程序 (*.exe)|*.exe" };
        if (dialog.ShowDialog(this) == true)
            MeetingSoftwarePath.Text = dialog.FileName;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Password.Trim();
        if (key.Any(ch => ch <= ' ' || ch > '~'))
        {
            ShowError("API Key 包含空格或无效字符，请重新复制 DeepSeek 开放平台密钥。");
            return;
        }

        var directory = Environment.ExpandEnvironmentVariables(DocumentDirectory.Text.Trim());
        if (directory.Length == 0 || !Path.IsPathFullyQualified(directory))
        {
            ShowError("请输入完整的纪要目录，或点击「选择文件夹」。");
            return;
        }

        var meetingSoftwarePath = Environment.ExpandEnvironmentVariables(MeetingSoftwarePath.Text.Trim().Trim('"'));
        if (meetingSoftwarePath.Length > 0 && !AppSettings.IsExecutablePath(meetingSoftwarePath))
        {
            ShowError("请选择会议软件的 .exe 程序文件，或留空关闭联动。");
            return;
        }

        try
        {
            var settings = new AppSettings(key, Path.GetFullPath(directory),
                meetingSoftwarePath.Length == 0 ? null : Path.GetFullPath(meetingSoftwarePath),
                SaveRecording.IsChecked == true, LiveSummaryEnabled.IsChecked == true);
            settings.Save();
            Settings = settings;
            DialogResult = true;
        }
        catch (CryptographicException)
        {
            ShowError("Windows 无法加密 API Key。请使用当前用户重新登录后保存。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowError("设置无法保存。请检查纪要目录和本机配置目录的权限。");
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        if (ErrorNotice.Visibility == Visibility.Visible)
            return;

        ErrorNotice.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
        {
            ErrorNotice.BeginAnimation(OpacityProperty, new DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(160))
            {
                FillBehavior = FillBehavior.Stop
            });
        }
    }
}
