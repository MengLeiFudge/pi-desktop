using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;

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

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsDialog(FontSize) { Owner = this };
        dialog.TerminalPoints = ConsoleView.TerminalPoints;
        if (dialog.ShowDialog() != true) return;
        ConsoleView.SetTerminalFontSize(dialog.TerminalPoints);
        FontSize = dialog.SelectedSize;
        SaveWindow();
    }

    private async void OnRebuildClick(object sender, RoutedEventArgs e)
    {
        RebuildMenuItem.IsEnabled = false;
        RebuildMenuItem.Header = "正在编译…";
        try
        {
            using var process = DesktopRebuild.Start();
            await process.WaitForExitAsync();
            if (IsVisible && process.ExitCode != 0)
            {
                var message = DesktopRebuild.ReadFailure() ?? $"脚本退出码为 {process.ExitCode}。";
                MessageBox.Show(this, message, "编译并重开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
        {
            if (IsVisible)
                MessageBox.Show(this, error.Message, "无法启动编译脚本", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RebuildMenuItem.Header = "编译并重开";
            RebuildMenuItem.IsEnabled = true;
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

    private void OnImportConfig(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 Pi 配置复刻包",
            Filter = "Pi 配置包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        var defaultDir = MigrationManager.DefaultConfigExportDir();
        if (Directory.Exists(defaultDir)) dialog.InitialDirectory = defaultDir;
        if (dialog.ShowDialog(this) != true) return;

        ImportConfigMenuItem.IsEnabled = false;
        ImportConfigMenuItem.Header = "正在导入配置…";

        try
        {
            var result = MigrationManager.ImportConfig(dialog.FileName);
            var backupText = result.BackupDir is not null ? $"\n覆盖前已备份旧文件到：\n{result.BackupDir}" : "";
            var authHint = result.CpaAuthStatus switch
            {
                CpaAuthSeedStatus.Seeded => $"\n\n已自动从本地 CLIProxyAPI 配置（{result.CpaAuthSource}）写入 auth.json，打开 Pi 即可直接使用模型。",
                CpaAuthSeedStatus.NotFound => "\n\n注意：配置包不含凭据文件 auth.json，且未在本机检测到 CLIProxyAPI 配置。首次打开 Pi 后请运行 /login custom 填入本地 CPA API Key（或复制旧机 auth.json），否则会提示 No models available。",
                CpaAuthSeedStatus.SkippedInvalidExisting => $"\n\n注意：检测到现有 auth.json（{result.CpaAuthSource}）无法安全解析，已保持原文件未覆盖，请手动核对凭据。",
                _ => "",
            };
            var answer = MessageBox.Show(
                this,
                $"已导入 {result.ImportedCount} 个配置文件到 {Shell.AgentDir}（跳过 {result.SkippedPrivateCount} 个私有条目）。{backupText}{authHint}\n\n是否立即运行「一键更新」安装 Pi 与全部工具？",
                "导入配置成功",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes)
                OnUpdatePi(sender, e);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            MessageBox.Show(this, error.Message, "导入配置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ImportConfigMenuItem.Header = "导入配置…";
            ImportConfigMenuItem.IsEnabled = true;
        }
    }

    private async void OnExportConfig(object sender, RoutedEventArgs e)
    {
        var initialDir = MigrationManager.DefaultConfigExportDir();
        var dialog = new OpenFolderDialog
        {
            Title = "选择配置导出目录",
        };
        if (Directory.Exists(initialDir)) dialog.InitialDirectory = initialDir;
        if (dialog.ShowDialog(this) != true) return;

        ExportConfigMenuItem.IsEnabled = false;
        ExportConfigMenuItem.Header = "正在导出配置…";
        try
        {
            var result = await MigrationManager.ExportConfigAsync(dialog.FolderName);
            PromptOpenExportFolder(
                "导出配置成功",
                $"配置复刻包已生成（{result.FileCount} 个文件）：\n{result.ZipPath}\n\n是否打开所在文件夹？",
                result.ZipPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            MessageBox.Show(this, error.Message, "导出配置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ExportConfigMenuItem.Header = "导出配置…";
            ExportConfigMenuItem.IsEnabled = true;
        }
    }

    private void OnExportExe(object sender, RoutedEventArgs e)
    {
        var initialDir = MigrationManager.DefaultExeExportDir();
        var dialog = new OpenFolderDialog
        {
            Title = "选择 PiDesk EXE 导出目录",
        };
        if (Directory.Exists(initialDir)) dialog.InitialDirectory = initialDir;
        if (dialog.ShowDialog(this) != true) return;

        ExportExeMenuItem.IsEnabled = false;
        ExportExeMenuItem.Header = "正在导出 EXE…";
        try
        {
            var result = MigrationManager.ExportExe(dialog.FolderName);
            PromptOpenExportFolder(
                "导出 EXE 成功",
                $"PiDesk 迁移包已生成（{result.FileCount} 个文件）：\n{result.ZipPath}\n\n是否打开所在文件夹？",
                result.ZipPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, error.Message, "导出 EXE 失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ExportExeMenuItem.Header = "导出 EXE…";
            ExportExeMenuItem.IsEnabled = true;
        }
    }

    private void PromptOpenExportFolder(string title, string message, string filePath)
    {
        if (MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes)
            return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
        }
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
