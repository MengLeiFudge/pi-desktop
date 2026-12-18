using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace PiDesk;

public partial class SettingsAbout : UserControl
{
    private readonly CancellationTokenSource _cancel = new();
    private DesktopUpdate? _update;
    private SettingsDialog Dialog => (SettingsDialog)Window.GetWindow(this);

    public SettingsAbout()
    {
        InitializeComponent();
        VersionLabel.Text = $"{DesktopUpdate.BuildLabel} · Windows x64";
        if (DesktopUpdate.SourceRoot != null) Developer.Visibility = Visibility.Visible;
    }

    internal void Cancel() => _cancel.Cancel();

    private async void OnCheck(object sender, RoutedEventArgs e)
    {
        Check.IsEnabled = false;
        Details.Visibility = Confirm.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        Status.Text = "正在检查 GitHub 稳定版…";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            var update = await DesktopUpdate.CheckAsync(timeout.Token);
            if (_cancel.IsCancellationRequested) return;
            _update = update;
            var source = DesktopUpdate.SourceRoot != null;
            VersionLabel.Text = $"{(source ? "源码版" : "发布版")}  {update.Current} · Windows x64";
            Status.Text = update.Available ? $"发现新版本 {update.Tag}" : $"无需更新 · 最新稳定版 {update.Tag}";
            Description.Text = "更新说明";
            Notes.Text = update.Notes;
            Details.Visibility = Visibility.Visible;
            if (!update.Available) return;
            var action = source ? "编译稳定版并快进 main 分支" : $"下载并校验 {update.Size / 1048576.0:F1} MB 安装包";
            Description.Text = $"确认后将{action}，然后重开面板。运行中的终端会保留。";
            Confirm.Content = source ? "更新源码并重开" : "下载并重开";
            Confirm.Visibility = Visibility.Visible;
        }
        catch (Exception error) { ShowError("检查更新失败", error); }
        finally
        {
            Progress.Visibility = Visibility.Collapsed;
            Check.IsEnabled = true;
        }
    }

    private async void OnInstall(object sender, RoutedEventArgs e)
    {
        var dialog = Dialog;
        if (_update == null || !dialog.ConfirmRestart()) return;
        Confirm.Visibility = Details.Visibility = Visibility.Collapsed;
        Check.IsEnabled = Rebuild.IsEnabled = false;
        dialog.SetBusy(true);
        dialog.Scroller.ScrollToTop();
        Progress.Visibility = Visibility.Visible;
        Status.Text = "正在准备更新…";
        var progress = new Progress<(string Text, double? Percent)>(state =>
        {
            if (Check.IsEnabled) return;
            Progress.IsIndeterminate = state.Percent == null;
            Progress.Value = state.Percent ?? 0;
            Status.Text = state.Percent is double percent ? $"{state.Text} {percent:F0}%" : state.Text;
        });
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var stage = await _update.PrepareAsync(progress, timeout.Token);
            dialog.SetBusy(false);
            dialog.Restart(stage);
        }
        catch (Exception error)
        {
            dialog.SetBusy(false);
            Progress.Visibility = Visibility.Collapsed;
            Check.IsEnabled = Rebuild.IsEnabled = true;
            ShowError("准备更新失败", error);
        }
    }

    private void ShowError(string title, Exception error)
    {
        if (_cancel.IsCancellationRequested) return;
        Status.Text = title;
        Description.Text = "";
        Details.Visibility = Visibility.Visible;
        Notes.Text = error switch
        {
            OperationCanceledException => "操作超时，请稍后再试。",
            System.Net.Http.HttpRequestException => $"无法从 GitHub 获取更新，请检查网络或稍后再试。\n\n{error.Message}",
            _ => error.Message,
        };
    }

    private void OnRebuild(object sender, RoutedEventArgs e)
    {
        if (Dialog.ConfirmRestart()) Dialog.Restart(null);
    }

    private void OnLink(object sender, RoutedEventArgs e)
    {
        var url = DesktopUpdate.GitHub + ((Hyperlink)sender).Tag;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Win32Exception error) { MessageBox.Show(Dialog, error.Message, "无法打开链接"); }
    }
}
