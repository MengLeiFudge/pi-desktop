using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace PiDesk;

public partial class BatchSessionDialog : Window
{
    private readonly List<WorkspaceItem> _workspaces;
    private readonly ISet<string> _openFiles;
    private List<SessionItem> _targets = new();
    private List<Sessions.DeleteCandidate> _candidates = new();
    private long _totalBytes;

    public bool IsPermanentDelete => ActionDeleteRadio.IsChecked == true;
    public int SelectedDays { get; private set; } = 14;
    public IReadOnlyList<SessionItem> SelectedTargets => _targets;
    public IReadOnlyList<Sessions.DeleteCandidate> SelectedCandidates => _candidates;

    public BatchSessionDialog(List<WorkspaceItem> workspaces, ISet<string> openFiles)
    {
        _workspaces = workspaces;
        _openFiles = openFiles;
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => UpdatePreview();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dark = 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        var captionColor = 0x00121212;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
        var textColor = 0x00F2F2F2;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TEXT_COLOR, ref textColor, sizeof(int));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var round = Native.DWMWCP_ROUND;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            var borderColor = 0x00333333;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
    }

    private int? ResolveDays()
    {
        if (DaysAllRadio.IsChecked == true) return 0;
        if (Days7Radio.IsChecked == true) return 7;
        if (Days14Radio.IsChecked == true) return 14;
        if (Days30Radio.IsChecked == true) return 30;
        if (Days90Radio.IsChecked == true) return 90;
        if (int.TryParse(CustomDaysInput.Text.Trim(), out var parsed) && parsed >= 0 && parsed <= 36500)
            return parsed;
        return null;
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdatePreview();
    }

    private void OnCustomDaysChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        var custom = DaysCustomRadio.IsChecked == true;
        CustomDaysPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        var deleteMode = IsPermanentDelete;
        OnlyArchivedCheck.Visibility = deleteMode ? Visibility.Visible : Visibility.Collapsed;

        var days = ResolveDays();
        if (days is null)
        {
            _targets = new List<SessionItem>();
            _totalBytes = 0;
            PreviewText.Text = "请输入有效的整数天数（0 ～ 36500，0 表示全部）。";
            PreviewText.Foreground = (Brush)FindResource("Warn");
            ConfirmButton.IsEnabled = false;
            return;
        }

        SelectedDays = days.Value;
        var onlyArchived = OnlyArchivedCheck.IsChecked == true;
        _targets = Sessions.SelectBatchTargets(_workspaces, days.Value, deleteMode, onlyArchived, _openFiles);

        long totalBytes = 0;
        var candidates = new List<Sessions.DeleteCandidate>();
        if (deleteMode)
        {
            foreach (var item in _targets)
            {
                try
                {
                    var info = new FileInfo(item.File);
                    if (info.Exists)
                    {
                        totalBytes += info.Length;
                        candidates.Add(new Sessions.DeleteCandidate(item.File, info.Length, info.LastWriteTimeUtc));
                    }
                }
                catch
                {
                }
            }
        }
        _candidates = candidates;
        _totalBytes = totalBytes;
        // 删除模式只统计磁盘上真实存在的文件，避免弹框说的数量和实际删掉的不一致。
        var actionCount = deleteMode ? candidates.Count : _targets.Count;

        var scopeDesc = days.Value == 0 ? "全部" : $"{days.Value} 天前";
        if (actionCount == 0)
        {
            PreviewText.Text = deleteMode
                ? $"没有符合条件的会话可删除（{scopeDesc}{(onlyArchived ? "、已归档" : "")}、未打开）。"
                : (days.Value == 0
                    ? "没有未打开的未归档会话需要归档。"
                    : $"没有超过 {days.Value} 天未活跃的未打开会话需要归档。");
            PreviewText.Foreground = (Brush)FindResource("Muted");
            ConfirmButton.Content = deleteMode ? "永久删除 (0)" : "确认归档 (0)";
            ConfirmButton.IsEnabled = false;
        }
        else if (deleteMode)
        {
            var vanished = _targets.Count - actionCount;
            var vanishedHint = vanished > 0 ? $"，另有 {vanished} 个文件已不存在、自动跳过" : "";
            PreviewText.Text = $"将永久删除 {actionCount} 个{(onlyArchived ? "已归档" : "")}会话文件（{scopeDesc}，共约 {FormatSize(totalBytes)}），已自动跳过正在打开或后台运行中的会话{vanishedHint}。此操作不可撤销！";
            PreviewText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FCA5A5"));
            ConfirmButton.Content = $"永久删除 ({actionCount})";
            ConfirmButton.IsEnabled = true;
        }
        else
        {
            PreviewText.Text = days.Value == 0
                ? $"将归档全部 {actionCount} 个未打开会话（不删文件，随时可在「已归档」中查看或恢复）。"
                : $"将归档 {actionCount} 个超过 {days.Value} 天未活跃的未打开会话（不删文件，随时可在「已归档」中查看或恢复）。";
            PreviewText.Foreground = (Brush)FindResource("Text");
            ConfirmButton.Content = $"确认归档 ({actionCount})";
            ConfirmButton.IsEnabled = true;
        }

        if (deleteMode)
        {
            ConfirmButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B91C1C"));
            ConfirmButton.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444"));
            ConfirmButton.Foreground = Brushes.White;
        }
        else
        {
            ConfirmButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2563EB"));
            ConfirmButton.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#60A5FA"));
            ConfirmButton.Foreground = Brushes.White;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        // 弹框期间文件可能已经被移走，按最终仍在磁盘上的项目数确认。
        var count = IsPermanentDelete ? _candidates.Count : _targets.Count;
        if (count == 0) return;
        if (IsPermanentDelete)
        {
            var check = MessageBox.Show(
                this,
                $"确定要永久删除这 {count} 个会话文件（共约 {FormatSize(_totalBytes)}）吗？\n\n文件将被直接从磁盘移除，无法恢复。",
                "确认永久删除",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning);
            if (check != MessageBoxResult.OK) return;
        }
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
