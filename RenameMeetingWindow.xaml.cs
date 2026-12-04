using System.Windows;

namespace MeetingMinutesAssistant;

public partial class RenameMeetingWindow : Window
{
    internal RenameMeetingWindow(string meetingName)
    {
        InitializeComponent();
        NameBox.Text = meetingName;
        NameBox.TextChanged += (_, _) => SaveButton.IsEnabled = MeetingName.Length > 0;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    internal string MeetingName => NameBox.Text.Trim();

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (MeetingName.Length > 0)
            DialogResult = true;
    }
}
