using System.Windows;
using System.Windows.Media;

namespace MeetingMinutesAssistant;

public partial class NoticeWindow : Window
{
    private NoticeWindow(Window? owner, string title, string message, bool warning)
    {
        InitializeComponent();
        if (owner is not null)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        Title = title;
        MessageText.Text = message;
        if (warning)
        {
            NoticeMark.Background = (Brush)FindResource("RedLight");
            NoticeIcon.Stroke = (Brush)FindResource("Red");
            NoticeIcon.Data = Geometry.Parse("M 8,1.5 L 14.8,13.5 H 1.2 Z M 8,5.5 V 8.5 M 8,10.8 V 11");
        }
    }

    internal static void Inform(Window? owner, string title, string message, bool warning = true)
    {
        var notice = new NoticeWindow(owner, title, message, warning);
        notice.AcceptButton.IsCancel = true;
        notice.AcceptButton.Focus();
        notice.ShowDialog();
    }

    internal static bool Confirm(Window owner, string title, string message, string action, bool destructive = false)
    {
        var notice = new NoticeWindow(owner, title, message, warning: destructive);
        notice.CancelButton.Visibility = Visibility.Visible;
        notice.AcceptButton.Content = action;
        if (destructive)
        {
            notice.AcceptButton.Style = (Style)notice.FindResource("StopButton");
            notice.AcceptButton.IsDefault = false;
            notice.CancelButton.IsDefault = true;
        }
        (destructive ? notice.CancelButton : notice.AcceptButton).Focus();
        return notice.ShowDialog() == true;
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
