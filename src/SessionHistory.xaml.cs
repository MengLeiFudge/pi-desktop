using System.IO;
using System.Windows;

namespace PiDesk;

public partial class SessionHistory : Window
{
    private readonly string _file;

    public SessionHistory(string file, string caption)
    {
        InitializeComponent();
        _file = file;
        Title = $"{caption} · 最近对话";
        Loaded += LoadHistory;
    }

    private async void LoadHistory(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        try
        {
            History.Text = await Task.Run(() => Sessions.RecentConversation(_file));
            History.ScrollToEnd();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            History.Text = $"读取会话失败。{error.Message}";
        }
        finally { RefreshButton.IsEnabled = true; }
    }
}
