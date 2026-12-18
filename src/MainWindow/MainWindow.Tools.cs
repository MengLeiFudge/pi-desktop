using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace PiDesk;

public partial class MainWindow
{
    private void OnDropdownButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnSettings(object sender, RoutedEventArgs e) => OpenSettings();

    private async void OpenSettings()
    {
        if (_closed || !IsEnabled || !SettingsMenuItem.IsEnabled) return;
        var dialog = new SettingsDialog(FontSize, ConsoleView.TerminalPoints, (size, points) =>
        {
            ConsoleView.SetTerminalFontSize(points);
            FontSize = size;
            SaveWindow();
        }) { Owner = this };
        dialog.UpdatePiRequested += () => OnUpdatePi(this, new RoutedEventArgs());
        if (dialog.ShowDialog() != true) return;

        SettingsMenuItem.IsEnabled = false;
        var title = dialog.RebuildRequested ? "编译并重开失败" : "PiDesk 更新失败";
        try
        {
            if (dialog.RebuildRequested) ShowHint("正在编译 PiDesk…");
            using var process = dialog.StagingDirectory is { } stage ? DesktopUpdate.Install(stage) : DesktopRebuild.Start();
            await process.WaitForExitAsync();
            if (!_closed && process.ExitCode != 0)
                MessageBox.Show(this, DesktopRebuild.ReadFailure() ?? $"脚本退出码为 {process.ExitCode}。", title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            if (!_closed) MessageBox.Show(this, error.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SettingsMenuItem.IsEnabled = true;
        }
    }

    private void OnUpdatePi(object sender, RoutedEventArgs e)
    {
        UpdateNotice.Visibility = Visibility.Collapsed;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (SideColumn.Width.Value < 1) SetSidebarOpen(true);
        var key = Terminal.OpenUpdate(home);
        if (key.Length == 0) return;
        SelectTemporaryTerminal(key, home, "Pi 更新");
        ScrollSidebarToTop();
    }

    private bool ConfirmTerminalSnapshot()
    {
        if (SyncTerminals()) return true;
        MessageBox.Show(this, "读取运行中的终端状态失败，请稍后重试。", "无法确认会话状态");
        return false;
    }

    private void OnPruneClick(object sender, RoutedEventArgs e)
    {
        var openFiles = Terminal.OpenSessionFiles();
        var dialog = new BatchSessionDialog(_loaded, openFiles) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedTargets.Count == 0) return;

        if (dialog.IsPermanentDelete)
        {
            // 最终确认后实时复核：跳过对话框打开期间被重新打开、处于关闭中、取消归档或文件大小/时间戳发生变化的会话。
            if (!ConfirmTerminalSnapshot()) return;
            var freshOpen = Terminal.OpenSessionFiles();
            var safeCandidates = new List<Sessions.DeleteCandidate>();
            var skippedActive = 0;
            foreach (var candidate in dialog.SelectedCandidates)
            {
                if (freshOpen.Contains(candidate.File))
                {
                    skippedActive += 1;
                    continue;
                }
                if (dialog.OnlyArchivedCheck.IsChecked == true && !Sessions.IsArchived(candidate.File))
                {
                    skippedActive += 1;
                    continue;
                }
                safeCandidates.Add(candidate);
            }

            var (removed, deleted, skippedChanged, failed) = Sessions.DeleteManyPermanently(safeCandidates);
            skippedActive += skippedChanged;
            ForgetRemovedSessions(removed);
            var parts = new List<string> { $"已永久删除 {deleted} 个旧会话" };
            if (skippedActive > 0) parts.Add($"跳过 {skippedActive} 个已打开或发生变化的项");
            if (failed > 0) parts.Add($"{failed} 个删除失败");
            var msg = string.Join("，", parts) + "。";
            if (_activeKey is null) ShowHint(msg);
        }
        else
        {
            if (!ConfirmTerminalSnapshot()) return;
            var open = Terminal.OpenSessionFiles();
            var archived = Sessions.ArchiveMany(dialog.SelectedTargets.Where(s => !open.Contains(s.File)));
            RenderCurrent();
            if (_activeKey is null)
                ShowHint($"已归档 {archived} 个 {dialog.SelectedDays} 天前的会话（可在「已归档」中查看）。");
        }
    }

    /// 批量永久删除后，把已删掉的会话从内存列表、行缓存和当前选中里移除并刷新。
    private void ForgetRemovedSessions(IReadOnlyCollection<string> removed)
    {
        var removedSet = removed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _indexedWorkspaces = null;
        foreach (var ws in _loaded)
            ws.Sessions.RemoveAll(s => removedSet.Contains(s.File));
        _loaded.RemoveAll(ws => ws.Sessions.Count == 0);
        foreach (var path in removed)
        {
            _vms.Remove(path);
            if (string.Equals(_activeFile, path, StringComparison.OrdinalIgnoreCase))
            {
                _activeKey = null;
                _activeFile = null;
                SetHeader("未打开会话", "");
            }
        }
        InvalidateSessionScan();
        RefreshUi(force: true, scheduleDiskReload: true);
    }
}
