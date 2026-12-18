using System.ComponentModel;
using System.Windows;

namespace PiDesk;

public partial class UpdateDialog : Window
{
    private readonly CancellationTokenSource _cancel = new();
    private DesktopUpdate? _update;
    private bool _building;
    internal string? StagingDirectory { get; private set; }

    public UpdateDialog() => InitializeComponent();

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            var update = await DesktopUpdate.CheckAsync(timeout.Token);
            if (_cancel.IsCancellationRequested) return;
            _update = update;
            var source = DesktopUpdate.SourceRoot != null;
            Versions.Text = $"{(source ? "源码版" : "发布版")}  {update.Current}    ·    最新稳定版  {update.Tag}";
            Status.Text = update.Available ? "有可用更新" : "无需更新";
            Notes.Text = update.Notes;
            Progress.Visibility = Visibility.Collapsed;
            if (!update.Available) { Dismiss.Content = "关闭"; return; }
            var action = source ? "编译稳定版并快进 main 分支" : $"下载并校验 {update.Size / 1048576.0:F1} MB 安装包";
            Notes.Text = $"确认后将{action}，然后重开面板。运行中的终端会保留。\n\n更新说明\n{update.Notes}";
            Confirm.Content = source ? "更新源码并重开" : "下载并重开";
            Confirm.Visibility = Visibility.Visible;
        }
        catch (Exception error) { ShowError("检查更新失败", error); }
    }

    private async void OnInstall(object sender, RoutedEventArgs e)
    {
        if (_update == null) return;
        Confirm.Visibility = Visibility.Collapsed;
        _building = DesktopUpdate.SourceRoot != null;
        Dismiss.IsEnabled = !_building;
        Progress.Visibility = Visibility.Visible;
        Status.Text = "正在准备更新…";
        var progress = new Progress<(string Text, double? Percent)>(state =>
        {
            Progress.IsIndeterminate = state.Percent == null;
            Progress.Value = state.Percent ?? 0;
            Status.Text = state.Percent is double percent ? $"{state.Text} {percent:F0}%" : state.Text;
        });
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            StagingDirectory = await _update.PrepareAsync(progress, timeout.Token);
            _building = false;
            if (!_cancel.IsCancellationRequested) DialogResult = true;
        }
        catch (Exception error) { ShowError("准备更新失败", error); }
    }

    private void ShowError(string title, Exception error)
    {
        if (_cancel.IsCancellationRequested) return;
        _building = false;
        Status.Text = title;
        Notes.Text = error switch
        {
            OperationCanceledException => "操作超时，请稍后再试。",
            System.Net.Http.HttpRequestException => $"无法从 GitHub 获取更新，请检查网络或稍后再试。\n\n{error.Message}",
            _ => error.Message,
        };
        Dismiss.IsEnabled = true;
        Dismiss.Content = "关闭";
        Progress.Visibility = Visibility.Collapsed;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_building) e.Cancel = true;
        else _cancel.Cancel();
    }
}
