using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace PiDesk;

public partial class SettingsDialog
{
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

        SetBusy(true, "正在导入配置…");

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
                $"已导入 {result.ImportedCount} 个配置文件到 {Shell.AgentDir}（跳过 {result.SkippedPrivateCount} 个私有条目）。{backupText}{authHint}\n\n是否立即运行「更新 Pi」安装 Pi 与全部工具？",
                "导入配置成功",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes)
                UpdatePiRequested?.Invoke();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            MessageBox.Show(this, error.Message, "导入配置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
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

        SetBusy(true, "正在导出配置…");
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
            SetBusy(false);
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
}
