using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PiDesk;

/// 工作区行右边的「处理中 / 开着」计数。
public sealed class CountsVm
{
    public string Run { get; init; } = "0";

    public string Open { get; init; } = "0";

    // 已打开但没在处理的终端数，即 Open - Run（启动中的也算在这里）。
    public string Idle { get; init; } = "0";

    public bool HasRun => Run != "0";

    public bool HasIdle => Idle != "0";

    public bool HasOpen => Open != "0";
}

public enum SessionStatus { Closed, Starting, Idle, Working }

/// 会话行（也兼容还没落盘的 PI 新会话 / SH 普通终端）。
public sealed class SessionVm : INotifyPropertyChanged
{
    private string _caption = "";
    private string _tooltipText = "";
    private bool _active;
    private bool _archived;
    private bool _external;
    private SessionStatus _status;
    private string _timeText = "";

    public required string Key { get; init; }

    public string? File { get; init; }

    public required string Cwd { get; init; }

    public string Caption
    {
        get => _caption;
        set { if (_caption == value) return; _caption = value; OnPropertyChanged(nameof(Caption)); }
    }

    public string TooltipText
    {
        get => _tooltipText;
        set { if (_tooltipText == value) return; _tooltipText = value; OnPropertyChanged(nameof(TooltipText)); }
    }

    public bool Active
    {
        get => _active;
        set { if (_active == value) return; _active = value; OnPropertyChanged(nameof(Active)); }
    }

    public bool Archived
    {
        get => _archived;
        set
        {
            if (_archived == value) return;
            _archived = value;
            OnPropertyChanged(nameof(Archived));
            OnPropertyChanged(nameof(ArchiveTip));
        }
    }

    public bool External
    {
        get => _external;
        set { if (_external == value) return; _external = value; OnPropertyChanged(nameof(External)); }
    }

    public string ArchiveTip => Archived ? "取消归档" : "归档会话";

    public bool IsUtility { get; init; }

    public Thickness RowMargin => IsUtility ? new Thickness(0, 0, 0, 2) : new Thickness(8, 0, 0, 2);

    // 终端区的行不缩进，内边距补上缩进量，让状态点和标题与工作区下的会话行落在同一列。
    public Thickness ContentMargin => IsUtility ? new Thickness(22, 0, 0, 0) : new Thickness(14, 0, 0, 0);

    public bool IsPending => File is null;

    public bool IsRunning => Status != SessionStatus.Closed;

    public string CloseTip => IsPending ? "关闭终端" : "关闭终端（保留会话记录）";

    public SessionStatus Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(StateTip));
        }
    }

    public string StateTip => Status switch
    {
        SessionStatus.Starting => "正在启动",
        SessionStatus.Working => "工作中",
        SessionStatus.Idle => "已打开 · 空闲",
        _ => "终端未打开",
    };

    public DateTime UpdatedAt { get; set; }

    public DateTime? WorkingSince { get; set; }

    public string TimeText
    {
        get => _timeText;
        set
        {
            if (_timeText == value) return;
            _timeText = value;
            OnPropertyChanged(nameof(TimeText));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class WorkspaceRowVm : INotifyPropertyChanged
{
    private string _chevronGeometry = "";
    private CountsVm _counts = new();
    private bool _active;
    private bool _expanded = true;

    public required string Cwd { get; init; }

    public required string Name { get; init; }

    public required string ChevronGeometry
    {
        get => _chevronGeometry;
        set { if (_chevronGeometry == value) return; _chevronGeometry = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChevronGeometry))); }
    }

    public CountsVm Counts
    {
        get => _counts;
        set
        {
            if (_counts.Run == value.Run && _counts.Open == value.Open) return;
            _counts = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Counts)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToolTip)));
        }
    }

    public string ToolTip => !Counts.HasOpen
        ? Cwd
        : $"{Cwd}\n已打开 {Counts.Open} 个终端：" + string.Join("，",
            new[] { Counts.HasRun ? $"{Counts.Run} 个处理中" : null, Counts.HasIdle ? $"{Counts.Idle} 个空闲" : null }
                .Where(part => part is not null));

    public bool Active
    {
        get => _active;
        set { if (_active == value) return; _active = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Active))); }
    }

    public bool Expanded
    {
        get => _expanded;
        set { if (_expanded == value) return; _expanded = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Expanded))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record LoadMoreRowVm
{
    public string? WorkspaceCwd { get; init; }

    public bool IsArchived { get; init; }

    public bool IsMoreWorkspaces { get; init; }

    public bool IsMoreSearch { get; init; }

    public required string Label { get; init; }

    private bool IsFooterButton => IsArchived || IsMoreWorkspaces || IsMoreSearch;

    public Thickness RowMargin => IsFooterButton ? new Thickness(0, 6, 0, 8) : new Thickness(8, 0, 0, 2);

    // 行内「加载更多」的文字与会话标题同列。
    public Thickness RowPadding => IsFooterButton ? new Thickness(8, 0, 8, 0) : new Thickness(33, 0, 8, 0);

    public double RowHeight => IsFooterButton ? 30 : 26;

    public HorizontalAlignment TextAlign => IsFooterButton ? HorizontalAlignment.Center : HorizontalAlignment.Left;

    public double TextSize => IsFooterButton ? 13 : 12;

    public Brush ButtonBg => IsFooterButton
        ? (Brush)Application.Current.FindResource("Layer")
        : Brushes.Transparent;

    public Brush ButtonBorder => IsFooterButton
        ? (Brush)Application.Current.FindResource("BorderStrong")
        : Brushes.Transparent;

    public Thickness ButtonBorderThickness => IsFooterButton ? new Thickness(1) : new Thickness(0);
}

/// 真正虚拟化且屏蔽 UI Automation 全量数据项枚举的侧栏列表控件：
/// 仅为当前视口内已实现的少量可见容器提供 AutomationPeer（O(视口行数)），
/// 彻底避免上千工作区/会话在 RDP / ToDesk / 输入法等 UIA 客户端存在时卡死 UI 线程。
public sealed class VirtualizedSidebarList : ItemsControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new RealizedOnlySidebarAutomationPeer(this);

    private sealed class RealizedOnlySidebarAutomationPeer(VirtualizedSidebarList owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override List<AutomationPeer> GetChildrenCore()
        {
            var result = new List<AutomationPeer>();
            var panel = FindItemsHost(owner);
            if (panel is null) return result;
            var count = VisualTreeHelper.GetChildrenCount(panel);
            for (var i = 0; i < count; i++)
            {
                if (VisualTreeHelper.GetChild(panel, i) is UIElement { IsVisible: true } child)
                {
                    var peer = CreatePeerForElement(child);
                    if (peer is not null) result.Add(peer);
                }
            }
            return result;
        }

        private static Panel? FindItemsHost(DependencyObject root)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is Panel p && p.IsItemsHost) return p;
                var found = FindItemsHost(child);
                if (found is not null) return found;
            }
            return null;
        }
    }
}

public partial class MainWindow : Window
{
    private const string ChevronExpanded = "M 1.5,3.5 L 5,7 L 8.5,3.5";
    private const string ChevronCollapsed = "M 3.5,1.5 L 7,5 L 3.5,8.5";
    private const int DwmNcRenderingPolicy = 2;
    private const int DwmNcRenderingEnabled = 2;
    private const int WmNcCalcSize = 0x0083;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;
    private const int WmNcHitTest = 0x0084;
    private const int WmNcMouseMove = 0x00A0;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmNcLButtonUp = 0x00A2;
    private const int WmNcMouseLeave = 0x02A2;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonUp = 0x0202;
    private const int HtMaxButton = 9;
    private const int WsMaximize = 0x01000000;
    private const int WvrRedraw = 0x0300;
    private const uint TmeLeave = 0x00000002;
    private const uint TmeNonClient = 0x00000010;
    private const int SmCxSizeFrame = 32;
    private const int SmCySizeFrame = 33;
    private const int SmCxPaddedBorder = 92;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseTracking
    {
        public uint Size;
        public uint Flags;
        public IntPtr Window;
        public uint HoverTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref MouseTracking tracking);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private readonly DispatcherTimer _refresh = new() { Interval = TerminalSyncInterval };
    private readonly DispatcherTimer _watchDebounce = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private FileSystemWatcher? _sessionsWatcher;
    private readonly Dictionary<string, SessionVm> _vms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WorkspaceRowVm> _wsRowVms = new(StringComparer.OrdinalIgnoreCase);
    private List<WorkspaceItem>? _indexedWorkspaces;
    private HashSet<string> _loadedFiles = new(StringComparer.OrdinalIgnoreCase);
    private string _lastTerminalSignature = "";
    private List<string> _lastUtilityKeys = new();
    private int _loadGeneration;
    private int _watcherCreateFailures;
    private DateTime _watcherRetryAtUtc = DateTime.MinValue;
    private int _watchRefreshQueued;
    private TimeSpan _sessionScanInterval = IdleSessionScanInterval;
    private DateTime _nextSessionScanAtUtc = DateTime.MinValue;
    private DispatcherOperation? _pendingFocusRestore;
    private bool _closed;
    private readonly Dictionary<string, int> _workspaceLimits = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _collapsed = new(StringComparer.OrdinalIgnoreCase);
    private const int DefaultSessionsPerWorkspace = 15;
    private const int DefaultWorkspacePageLimit = 30;
    private const int MaxSearchResults = 60;

    // 终端窗口同步固定每 4 秒；会话目录扫描在 watcher 健康时降为 5 分钟兜底，watcher 不可用才回到 4 秒。
    private static readonly TimeSpan TerminalSyncInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan IdleSessionScanInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WatcherRetryMaxDelay = TimeSpan.FromSeconds(60);
    private List<string> _workOrder = new();
    private List<WorkspaceItem> _loaded = new();
    private string? _activeKey;
    private string? _activeFile;
    private string? _activeCwd;
    private string _headerCwd = "";
    private int _copyHintVersion;
    private double _savedSidebarWidth = 345;
    private string _signature = "";
    private Point? _dragStart;
    private bool _isDragging;
    // 侧栏当前显示的行，只按差异增删，见 ApplySidebarRows。
    private ObservableCollection<object>? _sidebarRows;
    private bool _maximizePressed;
    // Win11 上由 WindowChromeHook 自行计算最大化时的客户区，不再用 WindowLayout.Margin 补偿屏幕外的边框。
    private bool _hookOwnsMaximizedFrame;
    private bool _loadingSessions;
    private bool _pollAgain;
    private bool _showArchived;
    private readonly HashSet<string> _collapsedArchives = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _collapsedArchiveSearch = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> CollapsedArchiveWorkspaces => Filter.Text.Trim().Length == 0 ? _collapsedArchives : _collapsedArchiveSearch;
    private bool _hasCustomWorkOrder;
    private bool _hasFullSessionScan;
    private bool _initialCollapseApplied;
    private int _renderMeasureVersion;
    private int _archivedLimit = 50;
    private int _workspacePageLimit = DefaultWorkspacePageLimit;
    private int _searchLimit = MaxSearchResults;
    private HostCommandListener? _hostCommands;

    private static readonly string StatePath = Path.Combine(App.Storage, "window.json");

    public MainWindow()
    {
        InitializeComponent();
        Terminal.AttachView(ConsoleView);
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        if (directory.Name.Equals("out", StringComparison.OrdinalIgnoreCase) && directory.Parent is { } source
            && File.Exists(Path.Combine(source.FullName, "PiDesk.csproj"))
            && File.Exists(Path.Combine(source.FullName, "scripts", "rebuild.ps1")))
            RebuildMenuItem.Visibility = ExportExeMenuItem.Visibility = Visibility.Visible;
        SourceInitialized += OnWindowSourceInitialized;
        DpiChanged += (_, e) => UpdateWindowInsets(e.NewDpi);
        RestoreWindow();
        Terminal.SessionRebound += (oldKey, file) =>
        {
            _vms.Remove(oldKey);
            if (!string.Equals(_activeKey, oldKey, StringComparison.OrdinalIgnoreCase)) return;
            _activeKey = file;
            _activeFile = file;
        };
        Terminal.BackgroundStartFailed += message =>
        {
            UpdateNotice.Text = $"后台终端启动失败。{message}";
            UpdateNotice.Visibility = Visibility.Visible;
        };
        Terminal.StartFailed += (key, message) =>
        {
            var update = key.StartsWith("update:", StringComparison.Ordinal);
            if (update)
            {
                UpdateNotice.Text = $"无法打开 Pi 更新。{message}";
                UpdateNotice.Visibility = Visibility.Visible;
            }
            if (string.Equals(_activeKey, key, StringComparison.OrdinalIgnoreCase) || _activeKey is null)
            {
                _activeKey = null;
                _activeFile = null;
                SetHeader("未打开会话", "");
                ShowHint(message);
            }
            if (update) return;
            MessageBox.Show(this, message, "终端启动失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        Terminal.Alert += message =>
        {
            TerminalWindow.Log(message);
            MessageBox.Show(this, message, "终端提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        // 启动时不阻塞 UI 线程扫盘：先完成首帧渲染，再重接脱离终端，然后才启动监听/轮询/宿主命令，彻底杜绝启动竞态。
        _hostCommands = new HostCommandListener(Dispatcher, HandleHostCommand);
        _refresh.Tick += (_, _) => OnPollTick();
        _watchDebounce.Tick += (_, _) =>
        {
            _watchDebounce.Stop();
            _nextSessionScanAtUtc = DateTime.MinValue;
            OnPollTick();
        };
        _clock.Tick += (_, _) => UpdateTimes();
        _clock.Start();
        UpdatePlaceholder();
        Closing += OnWindowClosing;
        Activated += OnWindowActivated;
        Deactivated += OnWindowDeactivated;
        ContentRendered += OnWindowContentRendered;
    }

    private async void OnWindowContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnWindowContentRendered;
        try
        {
            await OpenFromCommandLineAsync();
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"启动命令行恢复失败：{error.Message}");
        }
        finally
        {
            if (!_closed)
            {
                TryStartSessionsWatcher();
                _hostCommands?.Start();
                _refresh.Start();
                OnPollTick();
            }
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        // 只恢复焦点：watcher/定时轮询已经在跟进状态，激活时不再额外触发磁盘扫描。
        RestoreTerminalFocus();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        // 失焦立刻停掉终端焦点恢复，先把输入交还 WPF；切回来再重新对焦。
        CancelPendingFocusRestore();
        Terminal.SuspendFocusRecovery();
    }

    // 拖完侧栏分隔条后把键盘焦点交还终端，而不是留在分隔条上。
    private void OnSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        RestoreTerminalFocus();

    private void RestoreTerminalFocus()
    {
        CancelPendingFocusRestore();
        _pendingFocusRestore = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            _pendingFocusRestore = null;
            if (IsActive && !Filter.IsKeyboardFocusWithin) Terminal.FocusActive();
        }));
    }

    private void CancelPendingFocusRestore()
    {
        if (_pendingFocusRestore is { Status: DispatcherOperationStatus.Pending } pending) pending.Abort();
        _pendingFocusRestore = null;
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        HwndSource.FromHwnd(hwnd)?.AddHook(SizeMoveHook);

        var dark = 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        var rendering = DwmNcRenderingEnabled;
        Native.DwmSetWindowAttribute(hwnd, DwmNcRenderingPolicy, ref rendering, sizeof(int));

        // DWM 颜色使用 COLORREF（0x00BBGGRR）。
        var captionColor = 0x00121212;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
        var textColor = 0x00F2F2F2;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TEXT_COLOR, ref textColor, sizeof(int));

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            ApplyWindowCorners(hwnd);
            var borderColor = 0x00333333;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            // 后注册的钩子先于 WindowChrome 处理最大化按钮的命中测试。
            HwndSource.FromHwnd(hwnd)?.AddHook(WindowChromeHook);
            _hookOwnsMaximizedFrame = true;
            // GlassFrameThickness 为 0 时 WindowChrome 每次改尺寸都会 SetWindowRgn：带窗口区域的顶层窗口
            // 不再由 DWM 绘制边框，缩放时会露出经典样式边框，并整窗重绘拖慢缩放。非 0 时改用 DWM 扩展边框，
            // 不设窗口区域；底部 1 像素被不透明背景覆盖，不可见。
            if (System.Windows.Shell.WindowChrome.GetWindowChrome(this) is { } chrome)
                chrome.GlassFrameThickness = new Thickness(0, 0, 0, 1);
            Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, Native.SWP_FRAMECHANGED |
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }
        UpdateWindowInsets(VisualTreeHelper.GetDpi(this));
    }

    private IntPtr SizeMoveHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmEnterSizeMove) Terminal.SetInteractiveResize(true);
        else if (message == WmExitSizeMove) Terminal.SetInteractiveResize(false);
        return IntPtr.Zero;
    }

    private void ApplyWindowCorners(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        var preference = WindowState == WindowState.Maximized
            ? Native.DWMWCP_DONOTROUND
            : Native.DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
    }

    private IntPtr WindowChromeHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmNcCalcSize)
        {
            var bounds = Marshal.PtrToStructure<Native.RECT>(lParam);
            if ((Native.GetWindowLong(hwnd, Native.GWL_STYLE) & WsMaximize) == 0)
            {
                // 常态客户区与窗口左上角重合，只在底部保留一个物理像素的非客户区让 DWM 绘制原生窗口阴影。
                // 不保留左右下的系统边框：客户区相对窗口偏移后，DWM 缩放时合成跨进程的 WT 内容会左右跳动。
                bounds.Bottom -= 1;
            }
            else
            {
                // 最大化时窗口四周超出屏幕一圈调整边框。把这圈算作非客户区交给 DWM 裁剪，
                // 否则没有窗口区域裁剪时，客户区会渗到相邻显示器。
                var dpi = GetDpiForWindow(hwnd);
                var x = GetSystemMetricsForDpi(SmCxSizeFrame, dpi) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
                var y = GetSystemMetricsForDpi(SmCySizeFrame, dpi) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
                bounds.Left += x;
                bounds.Right -= x;
                bounds.Top += y;
                bounds.Bottom -= y;
            }
            Marshal.StructureToPtr(bounds, lParam, false);
            handled = true;
            return wParam == IntPtr.Zero ? IntPtr.Zero : new IntPtr(WvrRedraw);
        }

        if (message == WmNcHitTest && MaximizeWindowButton is { IsLoaded: true, IsVisible: true } button)
        {
            var packed = lParam.ToInt64();
            var screenPoint = new Point(unchecked((short)packed), unchecked((short)(packed >> 16)));
            var point = button.PointFromScreen(screenPoint);
            if (new Rect(button.RenderSize).Contains(point))
            {
                // Windows 使用 HTMAXBUTTON 显示贴靠布局并执行原生最大化或还原。
                handled = true;
                return new IntPtr(HtMaxButton);
            }
        }
        if (message == WmNcLButtonDown && wParam.ToInt32() == HtMaxButton)
        {
            _maximizePressed = true;
            MaximizeWindowButton.Tag = "Pressed";
            handled = true;
            return IntPtr.Zero;
        }
        if (message == WmNcLButtonUp && wParam.ToInt32() == HtMaxButton)
        {
            var wasPressed = _maximizePressed;
            _maximizePressed = false;
            MaximizeWindowButton.Tag = null;
            if (wasPressed) ToggleMaximizeWindow();
            handled = true;
            return IntPtr.Zero;
        }
        if (message == WmNcMouseMove && wParam.ToInt32() == HtMaxButton)
        {
            if (MaximizeWindowButton.Tag is null)
            {
                MaximizeWindowButton.Tag = _maximizePressed ? "Pressed" : "Hover";
                var tracking = new MouseTracking
                {
                    Size = (uint)Marshal.SizeOf<MouseTracking>(),
                    Flags = TmeLeave | TmeNonClient,
                    Window = hwnd,
                };
                TrackMouseEvent(ref tracking);
            }
        }
        else if (message is WmNcMouseMove or WmNcMouseLeave or WmMouseMove or WmLButtonUp)
        {
            _maximizePressed = false;
            MaximizeWindowButton.Tag = null;
        }
        return IntPtr.Zero;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        Terminal.SetHostMinimized(WindowState == WindowState.Minimized);
        _maximizePressed = false;
        MaximizeWindowButton.Tag = null;
        ApplyWindowCorners(new WindowInteropHelper(this).Handle);
        UpdateWindowInsets(VisualTreeHelper.GetDpi(this));
    }

    private void UpdateWindowInsets(DpiScale dpi)
    {
        if (WindowState != WindowState.Maximized || _hookOwnsMaximizedFrame)
        {
            WindowLayout.Margin = new Thickness(0);
            return;
        }

        // 最大化时原生调整尺寸边框仍占据屏幕外的空间，包含系统的额外边框内衬。
        var dpiX = (uint)Math.Round(dpi.PixelsPerInchX);
        var dpiY = (uint)Math.Round(dpi.PixelsPerInchY);
        var horizontal = (GetSystemMetricsForDpi(SmCxSizeFrame, dpiX) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpiX)) / dpi.DpiScaleX;
        var vertical = (GetSystemMetricsForDpi(SmCySizeFrame, dpiY) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpiY)) / dpi.DpiScaleY;
        WindowLayout.Margin = new Thickness(horizontal, vertical, horizontal, vertical);
    }

    private void OnMinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximizeWindow(object sender, RoutedEventArgs e) => ToggleMaximizeWindow();

    private void ToggleMaximizeWindow()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void OnCloseWindow(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void RestoreWindow()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            var saved = JsonSerializer.Deserialize<WindowStateData>(File.ReadAllText(StatePath));
            if (saved is null) return;
            if (saved.FontSize is >= 12 and <= 20) FontSize = saved.FontSize;
            if (saved.TerminalPoints is >= 7 and <= 36) ConsoleView.SetTerminalFontSize(saved.TerminalPoints);
            var screen = SystemParameters.WorkArea;
            if (saved.Width >= 600 && saved.Height >= 400)
            {
                Width = Math.Min(saved.Width, screen.Width);
                Height = Math.Min(saved.Height, screen.Height);
            }
            if (saved.Left > screen.Left - 100 && saved.Top > screen.Top - 50 &&
                saved.Left < screen.Right - 200 && saved.Top < screen.Bottom - 200)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = saved.Left;
                Top = saved.Top;
            }
            if (saved.Sidebar >= 150 && saved.Sidebar <= 640)
            {
                _savedSidebarWidth = saved.Sidebar;
                SideColumn.Width = new GridLength(saved.Sidebar);
            }
            if (saved.SidebarCollapsed)
            {
                SetSidebarOpen(false);
            }
            if (saved.Collapsed is not null)
            {
                foreach (var cwd in saved.Collapsed)
                {
                    if (!string.IsNullOrWhiteSpace(cwd)) _collapsed.Add(cwd);
                }
            }
            if (saved.WorkOrder is not null)
            {
                _workOrder = saved.WorkOrder.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                _hasCustomWorkOrder = _workOrder.Count > 0;
            }
            if (saved.Maximized) WindowState = WindowState.Maximized;
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"读窗口状态失败：{error.Message}");
        }
    }

    private void SaveWindow()
    {
        try
        {
            var area = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            var collapsed = SideColumn.Width.Value < 1;
            var sidebarWidth = collapsed ? _savedSidebarWidth : SideColumn.Width.Value;
            var data = new WindowStateData
            {
                Left = area.Left,
                Top = area.Top,
                Width = area.Width,
                Height = area.Height,
                Maximized = WindowState == WindowState.Maximized,
                FontSize = FontSize,
                TerminalPoints = ConsoleView.TerminalPoints,
                Sidebar = sidebarWidth,
                SidebarCollapsed = collapsed,
                Collapsed = _collapsed.ToList(),
                WorkOrder = _hasCustomWorkOrder ? _workOrder : new List<string>(),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var temp = $"{StatePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(data));
            File.Move(temp, StatePath, overwrite: true);
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"写窗口状态失败：{error.Message}");
        }
    }

    private sealed class WindowStateData
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Maximized { get; set; }
        public double FontSize { get; set; }
        public int TerminalPoints { get; set; }
        public double Sidebar { get; set; }
        public bool SidebarCollapsed { get; set; }
        public List<string>? Collapsed { get; set; }
        public List<string>? WorkOrder { get; set; }
    }

    private async Task OpenFromCommandLineAsync()
    {
        var restored = await Terminal.ConnectAndRestoreAsync();
        if (_closed) return;
        RestoreDetachedTerminals(restored);
        var arguments = Environment.GetCommandLineArgs();
        for (var index = 1; index < arguments.Length - 1; index += 1)
        {
            if (arguments[index] == "--restore-rebuild")
            {
                await RestoreRebuildSessions(arguments[index + 1]);
                return;
            }
            if (arguments[index] == "--cwd")
            {
                var folder = arguments[index + 1];
                if (!Directory.Exists(folder)) return;
                var full = Path.GetFullPath(folder);
                OpenTerminal(null, full, "新会话");
                return;
            }
            if (arguments[index] != "--session") continue;
            var file = Path.GetFullPath(arguments[index + 1]);
            if (!File.Exists(file)) return;
            var session = Sessions.DescribeSingle(file);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            OpenTerminal(session?.File ?? file, session?.Cwd ?? home, session?.Caption ?? Path.GetFileNameWithoutExtension(file));
            return;
        }
    }

    private static Task<List<WorkspaceItem>> LoadSessionsAsync() => Task.Run(() =>
    {
        var prev = Thread.CurrentThread.Priority;
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            return Sessions.Load();
        }
        finally
        {
            Thread.CurrentThread.Priority = prev;
        }
    });

    private void RestoreDetachedTerminals((int Count, string? ActiveKey) restored)
    {
        var (reattached, activeKey) = restored;
        if (reattached == 0) return;

        if (activeKey is not null)
        {
            _activeKey = activeKey;
            _activeFile = IsTempKey(activeKey) ? null : activeKey;
        }
        RefreshUi(force: true);

        if (_activeKey is null || !Terminal.ActivateKey(_activeKey)) return;

        string cwd;
        string caption;
        if (_vms.TryGetValue(_activeKey, out var vm))
        {
            cwd = vm.Cwd;
            caption = vm.Caption;
        }
        else if (Terminal.TryGetWindowInfo(_activeKey, out _, out var infoCwd, out _, out _, out _, out _))
        {
            cwd = infoCwd;
            caption = _activeKey.StartsWith("shell:", StringComparison.Ordinal) ? "终端"
                : _activeKey.StartsWith("update:", StringComparison.Ordinal) ? "一键更新 Pi"
                : _activeKey.StartsWith("check:", StringComparison.Ordinal) ? "环境自检"
                : "新会话";
        }
        else
        {
            return;
        }

        _activeCwd = cwd;
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        SetHeader(caption, cwd);
    }

    private async Task RestoreRebuildSessions(string path)
    {
        RebuildMenuItem.IsEnabled = false;
        try
        {
            var state = DesktopRebuild.TakeSessions(path);
            if (state is null) return;
            if (_loaded.Count == 0) _loaded = await LoadSessionsAsync();
            var captions = _loaded.SelectMany(workspace => workspace.Sessions)
                .ToDictionary(session => session.File, session => session.Caption, StringComparer.OrdinalIgnoreCase);
            var groups = state.Sessions.GroupBy(session => session.File, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => string.Equals(group.Key, state.ActiveFile, StringComparison.OrdinalIgnoreCase));
            var skipped = new List<string>();
            var wait = Stopwatch.StartNew();
            foreach (var group in groups)
            {
                var session = group.First();
                if (Terminal.IsOpen(session.File) || Terminal.IsStarting(session.File)) continue;
                while (IsVisible && wait.Elapsed < TimeSpan.FromSeconds(12)
                    && group.Any(item => TerminalWindow.FindHandle(item.TerminalTitle) != IntPtr.Zero))
                {
                    await Task.Delay(150);
                }
                if (!IsVisible) return;
                var caption = captions.GetValueOrDefault(session.File, Path.GetFileNameWithoutExtension(session.File));
                if (!File.Exists(session.File) || !Directory.Exists(session.Cwd)
                    || group.Any(item => TerminalWindow.FindHandle(item.TerminalTitle) != IntPtr.Zero))
                {
                    skipped.Add(caption);
                    continue;
                }
                OpenTerminal(session.File, session.Cwd, caption);
                await Task.Delay(900);
            }
            if (IsVisible && skipped.Count > 0)
            {
                MessageBox.Show(this, "以下会话未重开。请检查原终端是否已关闭、工作区和会话文件是否仍可用。\n\n"
                    + string.Join("\n", skipped), "恢复 Pi 会话", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            MessageBox.Show(this, error.Message, "无法读取要恢复的会话", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RebuildMenuItem.IsEnabled = true;
        }
    }

    private void EnsureSessionsWatcher()
    {
        if (_sessionsWatcher is not null) return;
        // 创建失败后退避重试，期间由快速轮询兜底，避免每个 tick 反复创建失败。
        if (DateTime.UtcNow < _watcherRetryAtUtc) return;
        TryStartSessionsWatcher();
    }

    private void TryStartSessionsWatcher()
    {
        if (_sessionsWatcher is not null) return;
        var root = Sessions.Root;
        if (!Directory.Exists(root))
        {
            ApplyPollingInterval();
            return;
        }
        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler onChanged = (_, e) =>
            {
                if (Sessions.AffectsScan(e.ChangeType, e.Name)) ScheduleWatchRefresh();
            };
            // 原子写入以临时文件改名为 .jsonl 落盘，新旧名任一相关都要重扫。
            RenamedEventHandler onRenamed = (_, e) =>
            {
                if (Sessions.AffectsScan(e.ChangeType, e.Name) || Sessions.AffectsScan(e.ChangeType, e.OldName))
                    ScheduleWatchRefresh();
            };
            watcher.Created += onChanged;
            watcher.Changed += onChanged;
            watcher.Deleted += onChanged;
            watcher.Renamed += onRenamed;
            watcher.Error += (_, error) => OnSessionsWatcherError(watcher, error);
            _sessionsWatcher = watcher;
            _watcherCreateFailures = 0;
            _watcherRetryAtUtc = DateTime.MinValue;
        }
        catch (Exception error)
        {
            ScheduleWatcherRetry();
            TerminalWindow.Log($"启动会话目录监听失败，改用轮询兜底：{error.Message}");
        }
        ApplyPollingInterval();
    }

    private void OnSessionsWatcherError(FileSystemWatcher watcher, ErrorEventArgs error)
    {
        // 缓冲区溢出等错误会让 watcher 停上报，必须丢弃旧监听并立即全量重扫。
        TerminalWindow.Log($"会话目录监听中断，重建监听后重扫：{error.GetException().Message}");
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_closed || !ReferenceEquals(watcher, _sessionsWatcher)) return;
            DisposeSessionsWatcher();
            _nextSessionScanAtUtc = DateTime.MinValue;
            _watcherRetryAtUtc = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            ApplyPollingInterval();
            OnPollTick();
        }));
    }

    private void ScheduleWatcherRetry()
    {
        _watcherCreateFailures += 1;
        _watcherRetryAtUtc = DateTime.UtcNow
            + TimeSpan.FromSeconds(Math.Min(WatcherRetryMaxDelay.TotalSeconds, 5 * _watcherCreateFailures));
    }

    /// watcher 在线时把会话目录扫描降为低频兜底，watcher 不可用时恢复 4 秒扫描。终端同步不受影响，始终每 4 秒。
    private void ApplyPollingInterval()
    {
        _sessionScanInterval = _sessionsWatcher is not null ? IdleSessionScanInterval : TerminalSyncInterval;
    }

    /// 磁盘快照已变：作废正在进行的后台扫描结果，并让下一次轮询立即重扫。
    private void InvalidateSessionScan()
    {
        _loadGeneration++;
        _nextSessionScanAtUtc = DateTime.MinValue;
    }

    private void ScheduleWatchRefresh()
    {
        // watcher 回调在多个工作线程并发到达，用 Interlocked 保证只排一次重绘回调。
        if (Interlocked.Exchange(ref _watchRefreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Volatile.Write(ref _watchRefreshQueued, 0);
            if (_closed) return;
            if (!_watchDebounce.IsEnabled) _watchDebounce.Start();
        }));
    }

    private void DisposeSessionsWatcher()
    {
        if (_sessionsWatcher is null) return;
        try
        {
            _sessionsWatcher.EnableRaisingEvents = false;
            _sessionsWatcher.Dispose();
        }
        catch
        {
            // Ignore watcher dispose failure.
        }
        _sessionsWatcher = null;
        ApplyPollingInterval();
    }

    private async void OnPollTick()
    {
        if (_closed) return;
        EnsureSessionsWatcher();
        if (_isDragging) return;
        if (DateTime.UtcNow < _nextSessionScanAtUtc)
        {
            SyncTerminals(forceExternalScan: false);
            if (_lastTerminalSignature != TerminalSignature())
            {
                ClearExitedSelection();
                EnsureWorkOrder();
                RenderCurrent();
            }
            return;
        }
        if (_loadingSessions)
        {
            _pollAgain = true;
            return;
        }
        _loadingSessions = true;
        try
        {
            do
            {
                _pollAgain = false;
                var generation = _loadGeneration;
                _nextSessionScanAtUtc = DateTime.UtcNow + _sessionScanInterval;
                List<WorkspaceItem> loaded;
                try
                {
                    loaded = await LoadSessionsAsync();
                }
                catch (Exception error)
                {
                    _nextSessionScanAtUtc = DateTime.MinValue;
                    TerminalWindow.Log($"后台扫描会话失败，保留上次快照：{error.Message}");
                    break;
                }
                if (_closed) return;
                if (_isDragging) { _nextSessionScanAtUtc = DateTime.MinValue; return; }
                if (generation != _loadGeneration)
                {
                    // 扫描期间用户删了会话或手动刷新过，丢掉这份旧快照重新扫描。
                    _pollAgain = true;
                    continue;
                }
                _loaded = loaded;
                _hasFullSessionScan = true;
                SyncTerminals(forceExternalScan: false);

                var stateShifted = ClearExitedSelection();
                EnsureWorkOrder();
                var signature = Signature();
                if (stateShifted || signature != _signature)
                {
                    _signature = signature;
                    Render();
                }
                else
                {
                    foreach (var workspace in _loaded)
                    {
                        foreach (var session in workspace.Sessions)
                        {
                            if (_vms.TryGetValue(session.File, out var vm))
                                vm.UpdatedAt = session.UpdatedAt;
                        }
                    }
                }
                UpdateTimes();
            } while (_pollAgain && !_isDragging);
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"轮询刷新异常：{error.Message}");
        }
        finally
        {
            _loadingSessions = false;
        }
    }

    private bool ClearExitedSelection()
    {
        if (_activeKey is null || Terminal.IsOpen(_activeKey) || Terminal.IsStarting(_activeKey)) return false;
        _activeKey = null;
        _activeFile = null;
        ShowHint("进程已退出。点左侧会话可重新打开。");
        SetHeader("未打开会话", "");
        return true;
    }

    private void RefreshUi(bool force = false, bool scheduleDiskReload = false)
    {
        if (_isDragging) return;
        SyncTerminals(forceExternalScan: false);
        EnsureWorkOrder();
        var signature = Signature();
        if (force || signature != _signature)
        {
            _signature = signature;
            Render();
        }
        UpdateTimes();
        if (scheduleDiskReload)
        {
            InvalidateSessionScan();
            OnPollTick();
        }
    }

    private bool SyncTerminals(bool forceExternalScan = true)
    {
        if (!ReferenceEquals(_indexedWorkspaces, _loaded))
        {
            _loadedFiles = _loaded.SelectMany(w => w.Sessions).Select(s => s.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _indexedWorkspaces = _loaded;
        }
        return Terminal.SyncWindows(_loadedFiles, forceExternalScan);
    }

    private void EnsureWorkOrder()
    {
        // 未手工拖拽排序前保持按最近活跃时间动态排序；且仅在完整扫描完成后再协调手工顺序，避免恢复期丢失隐藏工作区顺序。
        if (!_hasCustomWorkOrder || !_hasFullSessionScan) return;

        var allCwds = _loaded.Select(w => w.Cwd)
            .Concat(Terminal.PendingTerminals().Where(p => p.Kind == TerminalKind.Session).Select(p => p.Cwd))
            .Concat(Terminal.AllExternalTerms().Select(e => e.Cwd).Where(c => !string.IsNullOrWhiteSpace(c)).Cast<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var known = new HashSet<string>(_workOrder, StringComparer.OrdinalIgnoreCase);
        var fresh = allCwds.Where(cwd => !known.Contains(cwd)).ToList();
        if (fresh.Count > 0)
        {
            var alive = new HashSet<string>(allCwds, StringComparer.OrdinalIgnoreCase);
            _workOrder = fresh.Concat(_workOrder.Where(cwd => alive.Contains(cwd))).ToList();
        }
    }

    private List<WorkspaceItem> OrderedWorkspaces()
    {
        var byCwd = new Dictionary<string, WorkspaceItem>(StringComparer.OrdinalIgnoreCase);
        var loadedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in _loaded)
        {
            var copy = new WorkspaceItem { Cwd = w.Cwd, Name = w.Name };
            copy.Sessions.AddRange(w.Sessions);
            byCwd[w.Cwd] = copy;
            foreach (var s in w.Sessions) loadedFiles.Add(s.File);
        }
        foreach (var pending in Terminal.PendingTerminals().Where(p => p.Kind == TerminalKind.Session))
        {
            if (!byCwd.ContainsKey(pending.Cwd))
            {
                byCwd[pending.Cwd] = new WorkspaceItem { Cwd = pending.Cwd, Name = Sessions.FolderName(pending.Cwd) };
            }
        }
        foreach (var ext in Terminal.AllExternalTerms())
        {
            if (loadedFiles.Contains(ext.File) || string.IsNullOrWhiteSpace(ext.Cwd)) continue;
            loadedFiles.Add(ext.File);
            if (!byCwd.TryGetValue(ext.Cwd, out var ws))
            {
                ws = new WorkspaceItem { Cwd = ext.Cwd, Name = Sessions.FolderName(ext.Cwd) };
                byCwd[ext.Cwd] = ws;
            }
            var caption = !string.IsNullOrWhiteSpace(ext.SessionName)
                ? ext.SessionName!
                : Path.GetFileNameWithoutExtension(ext.File);
            ws.Sessions.Add(new SessionItem
            {
                File = ext.File,
                Id = ext.SessionId ?? Path.GetFileNameWithoutExtension(ext.File),
                Cwd = ext.Cwd,
                Title = ext.SessionName ?? "",
                Detail = "",
                Caption = caption,
                UpdatedAt = ext.WorkingSince ?? DateTime.Now,
            });
        }

        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _workOrder.Count; i++) rank[_workOrder[i]] = i;

        return byCwd.Values
            .OrderBy(w => rank.TryGetValue(w.Cwd, out var r) ? r : int.MaxValue)
            .ThenByDescending(w => w.Sessions.Count > 0 ? w.Sessions[0].UpdatedAt : DateTime.MinValue)
            .ThenBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private void RenderCurrent()
    {
        if (_isDragging) return;
        _signature = Signature();
        Render();
        UpdateTimes();
    }

    private string Signature()
    {
        var archivedSet = Sessions.SnapshotArchived();
        var sb = new System.Text.StringBuilder(4096);
        sb.Append(Filter.Text).Append('\n')
          .Append(_activeCwd ?? "").Append('\n')
          .Append(_activeKey ?? "").Append('\n')
          .Append(_activeFile ?? "").Append('\n')
          .Append(_showArchived ? $"arch:{_archivedLimit}" : $"arch:0:{_workspacePageLimit}:{_searchLimit}").Append('\n');
        foreach (var cwd in _workOrder) sb.Append(cwd).Append('\n');
        foreach (var c in (_showArchived ? CollapsedArchiveWorkspaces : _collapsed).OrderBy(item => item, StringComparer.OrdinalIgnoreCase)) sb.Append("col:").Append(c).Append('\n');
        foreach (var p in _workspaceLimits.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append("lim:").Append(p.Key).Append(':').Append(p.Value).Append('\n');
        foreach (var workspace in _loaded)
        {
            sb.Append("w:").Append(workspace.Cwd).Append('\n');
            // _loaded.Sessions 已按 UpdatedAt 降序排列，仅在有活跃终端时按 rank 区分即可避免每 4 秒全量 LINQ 排序分配。
            foreach (var session in workspace.Sessions)
            {
                var archived = archivedSet.Contains(session.File);
                var rank = SessionRank(session);
                sb.Append(session.File).Append('|').Append(rank).Append('|').Append(session.Id).Append('|')
                  .Append(session.Caption).Append('|').Append(session.Detail).Append('|').Append(archived ? '1' : '0');
                if (archived) sb.Append('|').Append(session.UpdatedAt.Ticks);
                sb.Append('\n');
            }
        }
        _lastTerminalSignature = TerminalSignature();
        return sb.Append(_lastTerminalSignature).ToString();
    }

    private string TerminalSignature()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var key in Terminal.OpenKeys())
        {
            var sinceTicks = Terminal.WorkingSince(key)?.Ticks ?? 0;
            sb.Append("t:").Append(key).Append(':').Append(Terminal.IsStarting(key) ? '1' : '0')
              .Append(':').Append(Terminal.IsOpen(key) ? '1' : '0').Append(':').Append(sinceTicks).Append('\n');
        }
        foreach (var ext in Terminal.ExternalSignatureParts()) sb.Append(ext).Append('\n');
        return sb.ToString();
    }

    private void Render()
    {
        var query = Filter.Text.Trim();
        var temporary = Terminal.PendingTerminals();
        var pendings = temporary.Where(item => item.Kind == TerminalKind.Session).ToList();
        var utilityVms = new List<SessionVm>();
        foreach (var item in temporary)
        {
            if (item.Kind != TerminalKind.Session) utilityVms.Add(ToPendingVm(item));
        }
        // 工具终端集合变化时才重设 ItemsSource；状态变化已由 INotifyPropertyChanged 就地更新。
        var utilityKeys = utilityVms.Select(vm => vm.Key).ToList();
        if (!utilityKeys.SequenceEqual(_lastUtilityKeys, StringComparer.OrdinalIgnoreCase))
        {
            TerminalList.ItemsSource = utilityVms;
            _lastUtilityKeys = utilityKeys;
        }
        var orderedWorkspaces = OrderedWorkspaces();
        var archivedSet = Sessions.SnapshotArchived();
        var displayIds = ShortIds(orderedWorkspaces);
        var archivedTotal = orderedWorkspaces.SelectMany(w => w.Sessions).Count(s => archivedSet.Contains(s.File));
        ArchivedToggleText.Text = archivedTotal > 0 ? $"已归档 {archivedTotal}" : "已归档";
        WorkspaceSectionTitle.Text = _showArchived ? "已归档" : "工作区";
        ShowArchivedToggle.IsChecked = _showArchived;

        var rows = new List<object>();
        var workspaceCount = 0;
        WorkspaceRowVm? firstWorkspaceRow = null;
        var visibleVmKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visibleWorkspaceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remainingArchived = 0;
        var shownArchived = 0;

        foreach (var item in temporary.Where(item => item.Kind != TerminalKind.Session))
            visibleVmKeys.Add(item.Key);

        var mutatedSignatureState = false;
        if (_showArchived)
        {
            var matched = new List<(WorkspaceItem Workspace, SessionItem Session)>();
            foreach (var workspace in orderedWorkspaces)
            {
                var wsMatch = query.Length == 0
                    || workspace.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || workspace.Cwd.Contains(query, StringComparison.OrdinalIgnoreCase);

                foreach (var session in workspace.Sessions)
                {
                    if (string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase))
                        TitleText.Text = session.Caption;
                    if (!archivedSet.Contains(session.File)) continue;
                    if (!wsMatch && !Matches(session, query)) continue;
                    matched.Add((workspace, session));
                }
            }

            matched.Sort((a, b) => b.Session.UpdatedAt.CompareTo(a.Session.UpdatedAt));
            var fullCountsByCwd = matched
                .GroupBy(x => x.Workspace.Cwd, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => (
                        Run: g.Count(x => Terminal.IsWorking(x.Session.File)),
                        Open: g.Count(x => Terminal.IsOpen(x.Session.File) || Terminal.IsStarting(x.Session.File) || Terminal.HasExternalLive(x.Session.File))),
                    StringComparer.OrdinalIgnoreCase);
            remainingArchived = Math.Max(0, matched.Count - _archivedLimit);
            var page = matched.Take(_archivedLimit).ToList();
            shownArchived = page.Count;

            foreach (var group in page.GroupBy(x => x.Workspace.Cwd, StringComparer.OrdinalIgnoreCase))
            {
                var ws = group.First().Workspace;
                var counts = fullCountsByCwd.GetValueOrDefault(ws.Cwd);
                visibleWorkspaceKeys.Add(ws.Cwd);
                var expanded = !CollapsedArchiveWorkspaces.Contains(ws.Cwd);
                rows.Add(GetOrUpdateWorkspaceRow(ws.Cwd, ws.Name, expanded ? ChevronExpanded : ChevronCollapsed,
                    counts.Run, counts.Open, active: false, expanded: expanded));
                workspaceCount += 1;
                if (!expanded) continue;
                foreach (var entry in group)
                {
                    visibleVmKeys.Add(entry.Session.File);
                    rows.Add(ToVm(entry.Session, displayIds));
                }
            }

            if (remainingArchived > 0)
            {
                rows.Add(new LoadMoreRowVm
                {
                    IsArchived = true,
                    Label = $"加载更多已归档（已加载 {shownArchived} / {shownArchived + remainingArchived}）",
                });
            }
        }
        else
        {
            if (_hasFullSessionScan && !_initialCollapseApplied && query.Length == 0 && orderedWorkspaces.Count > 0)
            {
                _initialCollapseApplied = true;
                var totalUnarchived = orderedWorkspaces.Sum(w => w.Sessions.Count(s => !archivedSet.Contains(s.File)));
                if (_collapsed.Count == 0 && (totalUnarchived > 80 || orderedWorkspaces.Count > 20) && orderedWorkspaces.Count > 5)
                {
                    var keepOpen = orderedWorkspaces
                        .OrderByDescending(w => w.Sessions.Any(s => Terminal.IsOpen(s.File) || Terminal.IsStarting(s.File) || Terminal.HasExternalLive(s.File)) ? 1 : 0)
                        .ThenByDescending(w => w.Sessions.Count > 0 ? w.Sessions.Max(s => s.UpdatedAt) : DateTime.MinValue)
                        .Take(5)
                        .Select(w => w.Cwd)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var w in orderedWorkspaces)
                    {
                        if (!keepOpen.Contains(w.Cwd) && _collapsed.Add(w.Cwd))
                            mutatedSignatureState = true;
                    }
                }
            }
            if (_activeCwd is null && _activeKey is null && query.Length == 0 && orderedWorkspaces.Count > 0)
            {
                var firstWithContent = orderedWorkspaces.FirstOrDefault(w =>
                    w.Sessions.Any(s => !archivedSet.Contains(s.File))
                    || pendings.Any(p => string.Equals(p.Cwd, w.Cwd, StringComparison.OrdinalIgnoreCase)));
                if (firstWithContent is not null)
                {
                    _activeCwd = firstWithContent.Cwd;
                    mutatedSignatureState = true;
                }
            }
            var searchBudget = query.Length > 0 ? _searchLimit : int.MaxValue;
            var hiddenSearchMatches = 0;
            var hiddenWorkspaceCount = 0;
            var nonLiveWorkspacesShown = 0;
            foreach (var workspace in orderedWorkspaces)
            {
                var wsMatch = query.Length == 0
                    || workspace.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || workspace.Cwd.Contains(query, StringComparison.OrdinalIgnoreCase);

                var wsPendings = pendings
                    .Where(p => string.Equals(p.Cwd, workspace.Cwd, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var matchedPendings = wsMatch ? wsPendings : new List<PendingTerminalInfo>();

                var viewSessions = workspace.Sessions
                    .Where(s => !archivedSet.Contains(s.File))
                    .OrderBy(SessionRank)
                    .ThenByDescending(s => s.UpdatedAt)
                    .ToList();

                foreach (var session in workspace.Sessions)
                {
                    if (string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase))
                        TitleText.Text = session.Caption;
                }

                var matchedSessions = new List<SessionItem>();
                foreach (var session in viewSessions)
                {
                    if (!wsMatch && !Matches(session, query)) continue;
                    matchedSessions.Add(session);
                }

                if (matchedSessions.Count == 0 && matchedPendings.Count == 0) continue;

                var hasLiveOrActive = wsPendings.Count > 0
                    || string.Equals(workspace.Cwd, _activeCwd, StringComparison.OrdinalIgnoreCase)
                    || viewSessions.Any(s => Terminal.IsOpen(s.File)
                        || Terminal.IsStarting(s.File)
                        || Terminal.HasExternalLive(s.File)
                        || string.Equals(s.File, _activeFile, StringComparison.OrdinalIgnoreCase));

                if (query.Length == 0 && !hasLiveOrActive)
                {
                    if (nonLiveWorkspacesShown >= _workspacePageLimit)
                    {
                        hiddenWorkspaceCount += 1;
                        continue;
                    }
                    nonLiveWorkspacesShown += 1;
                }

                var expanded = query.Length > 0 || !_collapsed.Contains(workspace.Cwd);
                var wsLimit = _workspaceLimits.GetValueOrDefault(workspace.Cwd, DefaultSessionsPerWorkspace);
                var effectiveLimit = query.Length > 0 ? searchBudget : wsLimit;

                var sessions = new List<SessionVm>();
                var shownFromDisk = 0;
                if (expanded)
                {
                    foreach (var p in matchedPendings)
                    {
                        visibleVmKeys.Add(p.Key);
                        sessions.Add(ToPendingVm(p));
                    }
                    foreach (var session in matchedSessions)
                    {
                        var mustShow = query.Length == 0 && (Terminal.IsOpen(session.File)
                            || Terminal.IsStarting(session.File)
                            || Terminal.HasExternalLive(session.File)
                            || string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase));
                        if (!mustShow && shownFromDisk >= effectiveLimit) continue;
                        visibleVmKeys.Add(session.File);
                        sessions.Add(ToVm(session, displayIds));
                        shownFromDisk += 1;
                    }
                    if (query.Length > 0)
                    {
                        searchBudget = Math.Max(0, searchBudget - shownFromDisk);
                        hiddenSearchMatches += Math.Max(0, matchedSessions.Count - shownFromDisk);
                    }
                }
                if (query.Length > 0 && sessions.Count == 0) continue;
                var remaining = query.Length == 0 && expanded ? Math.Max(0, matchedSessions.Count - shownFromDisk) : 0;

                var hasActiveChild = sessions.Any(s => s.Active);
                var runCount = viewSessions.Count(s => Terminal.IsWorking(s.File))
                               + wsPendings.Count(p => Terminal.IsWorking(p.Key));
                var openCount = viewSessions.Count(s => Terminal.IsOpen(s.File) || Terminal.IsStarting(s.File) || Terminal.HasExternalLive(s.File)) + wsPendings.Count;
                visibleWorkspaceKeys.Add(workspace.Cwd);
                var wsRow = GetOrUpdateWorkspaceRow(
                    workspace.Cwd,
                    workspace.Name,
                    expanded ? ChevronExpanded : ChevronCollapsed,
                    runCount,
                    openCount,
                    active: string.Equals(workspace.Cwd, _activeCwd, StringComparison.OrdinalIgnoreCase) && (!expanded || !hasActiveChild),
                    expanded: expanded);
                firstWorkspaceRow ??= wsRow;
                workspaceCount += 1;
                rows.Add(wsRow);
                if (expanded)
                {
                    foreach (var s in sessions) rows.Add(s);
                    if (remaining > 0)
                    {
                        rows.Add(new LoadMoreRowVm
                        {
                            WorkspaceCwd = workspace.Cwd,
                            Label = $"展开更多历史会话（还有 {remaining} 条）",
                        });
                    }
                }
            }

            if (query.Length > 0 && hiddenSearchMatches > 0)
            {
                rows.Add(new LoadMoreRowVm
                {
                    IsMoreSearch = true,
                    Label = $"加载更多搜索结果（还有 {hiddenSearchMatches} 条）",
                });
            }
            else if (hiddenWorkspaceCount > 0)
            {
                rows.Add(new LoadMoreRowVm
                {
                    IsMoreWorkspaces = true,
                    Label = $"加载更多工作区（已显示 {workspaceCount} / {workspaceCount + hiddenWorkspaceCount}）",
                });
            }
        }

        if (!_showArchived && _activeCwd is null && _activeKey is null && firstWorkspaceRow is not null)
        {
            firstWorkspaceRow.Active = true;
            _activeCwd = firstWorkspaceRow.Cwd;
            mutatedSignatureState = true;
        }

        ArchivedEmptyHint.Visibility = _showArchived && workspaceCount == 0 ? Visibility.Visible : Visibility.Collapsed;

        // 清理已不在列表里的旧 VM 缓存，避免字典持续持有已消失的会话与工作区（内存泄漏）。
        PruneSidebarCaches(visibleVmKeys, visibleWorkspaceKeys);

        var rowCount = rows.Count;
        var structureSame = _sidebarRows is not null && rows.SequenceEqual(_sidebarRows);

        if (mutatedSignatureState)
            _signature = Signature();

        if (!structureSame)
        {
            var layoutWatch = Stopwatch.StartNew();
            ApplySidebarRows(rows);

            var measureVersion = ++_renderMeasureVersion;
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (measureVersion != _renderMeasureVersion) return;
                layoutWatch.Stop();
                if (layoutWatch.ElapsedMilliseconds >= 1000)
                    TerminalWindow.Log($"警告：侧栏布局耗时 {layoutWatch.ElapsedMilliseconds} ms（rows={rowCount}, workspaces={workspaceCount}）");
            }));
        }
    }

    // 只替换前后相同部分之间的那一段。整体换 ItemsSource 会让虚拟化面板丢掉已测量的行高，
    // 按估算行高把原像素偏移重新定位，工作区行与会话行高度不同，于是滚动后反复展开/折叠时列表会一点点漂移。
    // 变化段过大（切换搜索、归档视图等）时逐条通知反而更慢，仍整体替换并按像素偏移恢复。
    private void ApplySidebarRows(List<object> rows)
    {
        const int maxIncrementalChanges = 200;
        var current = _sidebarRows;
        if (current is not null)
        {
            var prefix = 0;
            while (prefix < rows.Count && prefix < current.Count && Equals(rows[prefix], current[prefix])) prefix++;
            var suffix = 0;
            while (suffix < rows.Count - prefix && suffix < current.Count - prefix
                   && Equals(rows[^(suffix + 1)], current[current.Count - 1 - suffix]))
                suffix++;
            var removed = current.Count - prefix - suffix;
            var inserted = rows.Count - prefix - suffix;
            if (removed + inserted <= maxIncrementalChanges)
            {
                for (var i = removed - 1; i >= 0; i--) current.RemoveAt(prefix + i);
                for (var i = 0; i < inserted; i++) current.Insert(prefix + i, rows[prefix + i]);
                return;
            }
        }

        var scroll = WorkspaceList.Template?.FindName("PART_ScrollViewer", WorkspaceList) as ScrollViewer;
        var savedOffset = scroll?.VerticalOffset ?? 0;
        _sidebarRows = new ObservableCollection<object>(rows);
        WorkspaceList.ItemsSource = _sidebarRows;
        if (savedOffset > 0 && scroll is not null) scroll.ScrollToVerticalOffset(savedOffset);
    }

    private void PruneSidebarCaches(HashSet<string> visibleSessions, HashSet<string> visibleWorkspaces)
    {
        if (_vms.Count > visibleSessions.Count)
        {
            foreach (var staleKey in _vms.Keys.Where(key => !visibleSessions.Contains(key)).ToList())
                _vms.Remove(staleKey);
        }
        if (_wsRowVms.Count > visibleWorkspaces.Count)
        {
            foreach (var staleKey in _wsRowVms.Keys.Where(key => !visibleWorkspaces.Contains(key)).ToList())
                _wsRowVms.Remove(staleKey);
        }
    }

    private WorkspaceRowVm GetOrUpdateWorkspaceRow(string cwd, string name, string chevron, int runCount, int openCount, bool active, bool expanded)
    {
        if (!_wsRowVms.TryGetValue(cwd, out var vm))
        {
            vm = new WorkspaceRowVm
            {
                Cwd = cwd,
                Name = name,
                ChevronGeometry = chevron,
            };
            _wsRowVms[cwd] = vm;
        }
        vm.ChevronGeometry = chevron;
        vm.Counts = new CountsVm
        {
            Run = runCount.ToString(CultureInfo.InvariantCulture),
            Open = openCount.ToString(CultureInfo.InvariantCulture),
            Idle = Math.Max(0, openCount - runCount).ToString(CultureInfo.InvariantCulture),
        };
        vm.Active = active;
        vm.Expanded = expanded;
        return vm;
    }

    private int SessionRank(SessionItem session)
    {
        if (Terminal.IsWorking(session.File)) return 0;
        if (Terminal.IsOpen(session.File) || Terminal.IsStarting(session.File) || Terminal.HasExternalLive(session.File)) return 1;
        return 2;
    }

    private static bool Matches(SessionItem session, string query) =>
        session.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || session.Caption.Contains(query, StringComparison.OrdinalIgnoreCase)
        || session.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)
        || session.Cwd.Contains(query, StringComparison.OrdinalIgnoreCase);

    private SessionVm ToPendingVm(PendingTerminalInfo pending)
    {
        if (!_vms.TryGetValue(pending.Key, out var vm))
        {
            vm = new SessionVm
            {
                Key = pending.Key,
                Cwd = pending.Cwd,
                IsUtility = pending.Kind != TerminalKind.Session,
            };
            _vms[pending.Key] = vm;
        }
        vm.Caption = pending.Kind switch
        {
            TerminalKind.Update => "Pi 更新",
            TerminalKind.Check => "环境自检",
            TerminalKind.Shell => "终端",
            _ => "新会话",
        };
        vm.Status = pending.Starting ? SessionStatus.Starting : pending.Working ? SessionStatus.Working : SessionStatus.Idle;
        vm.TooltipText = $"{vm.Caption}\n{vm.StateTip}\n\n工作目录  {pending.Cwd}";
        vm.UpdatedAt = pending.StartedAt;
        vm.WorkingSince = vm.Status == SessionStatus.Working ? Terminal.WorkingSince(pending.Key) : null;
        vm.Active = string.Equals(pending.Key, _activeKey, StringComparison.OrdinalIgnoreCase);
        return vm;
    }

    /// 会话 id 是 UUIDv7，前 8 位是毫秒时间戳的高位，同一分钟不到建的会话前 8 位完全相同；
    /// 后 8 位是随机段，所以显示后 8 位，撞了再往左多取几位。
    private static Dictionary<string, string> ShortIds(List<WorkspaceItem> workspaces)
    {
        var ids = workspaces
            .SelectMany(w => w.Sessions)
            .Select(s => s.Id)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var suffixCounts = new Dictionary<string, int>(ids.Count, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var len = Math.Min(8, id.Length);
            var key = id[^len..];
            suffixCounts[key] = suffixCounts.GetValueOrDefault(key) + 1;
        }

        var map = new Dictionary<string, string>(ids.Count, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var length = Math.Min(8, id.Length);
            var text = id[^length..];
            if (suffixCounts.GetValueOrDefault(text) > 1)
            {
                while (length < id.Length && length < 13
                       && ids.Any(other => other != id && other.EndsWith(id[^length..], StringComparison.Ordinal)))
                {
                    length += 1;
                }
                text = id[^length..];
                if (ids.Any(other => other != id && other.EndsWith(text, StringComparison.Ordinal)))
                {
                    text = (id.Length > 4 ? id[..4] : "") + "…" + text;
                }
            }
            map[id] = text;
        }
        return map;
    }

    private static string ShortIdFor(SessionItem session, Dictionary<string, string> displayIds)
    {
        if (displayIds.TryGetValue(session.Id, out var shortId)) return shortId;
        return session.Id.Length > 8 ? session.Id[^8..] : session.Id;
    }

    private SessionVm ToVm(SessionItem session, Dictionary<string, string> displayIds)
    {
        if (!_vms.TryGetValue(session.File, out var vm))
        {
            vm = new SessionVm
            {
                Key = session.File,
                File = session.File,
                Cwd = session.Cwd,
            };
            _vms[session.File] = vm;
        }

        var starting = Terminal.IsStarting(session.File);
        var open = Terminal.IsOpen(session.File);
        var external = Terminal.ExternalTermsFor(session.File);
        var since = Terminal.WorkingSince(session.File);
        vm.Status = starting ? SessionStatus.Starting
            : since is not null ? SessionStatus.Working
            : (open || external.Count > 0) ? SessionStatus.Idle : SessionStatus.Closed;
        vm.External = external.Count > 0 && !open && !starting;
        vm.Caption = session.Caption;
        var shortId = ShortIdFor(session, displayIds);
        var summary = string.IsNullOrWhiteSpace(session.Detail) ? "" : $"\n\n首句  {session.Detail}";
        var externalHint = external.Count == 0
            ? ""
            : "\n\n其他终端中的 Pi："
              + string.Join("，", external.Select(e => $"{e.Tag[..8]} (PID {e.Pid} · {(e.WorkingSince is not null ? "工作中" : "空闲")})"))
              + "\n可右键只读查看最近对话，原终端会继续运行。";
        vm.TooltipText = $"{session.Caption}\n会话 ID  {shortId} · {vm.StateTip}{summary}{externalHint}\n\n工作目录  {session.Cwd}\n会话文件  {session.File}";
        vm.UpdatedAt = session.UpdatedAt;
        vm.WorkingSince = since;
        vm.Archived = Sessions.IsArchived(session.File);
        vm.Active = string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase);
        return vm;
    }

    private void UpdateTimes()
    {
        var now = DateTime.Now;
        var anyWorking = false;
        foreach (var vm in _vms.Values)
        {
            if (vm.WorkingSince is { } started)
            {
                anyWorking = true;
                vm.TimeText = FormatWorkingDuration(now - started);
            }
            else
            {
                vm.TimeText = FormatRelativeAge(now - vm.UpdatedAt);
            }
        }
        var targetInterval = anyWorking ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(15);
        if (_clock.Interval != targetInterval) _clock.Interval = targetInterval;
    }

    private static string FormatRelativeAge(TimeSpan span)
    {
        var seconds = Math.Max(0, (int)span.TotalSeconds);
        if (seconds < 60) return "刚刚";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes}分钟前";
        var hours = minutes / 60;
        if (hours < 24) return $"{hours}小时前";
        var days = hours / 24;
        if (days < 30) return $"{days}天前";
        if (days < 365) return $"{days / 30}个月前";
        return $"{days / 365}年前";
    }

    private static string FormatWorkingDuration(TimeSpan span)
    {
        var seconds = Math.Max(0, (int)span.TotalSeconds);
        if (seconds < 60) return $"{seconds}秒";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes}分{seconds % 60}秒";
        var hours = minutes / 60;
        if (hours < 24) return $"{hours}时{minutes % 60}分";
        return $"{hours / 24}天{hours % 24}时";
    }

    private void SetHeader(string title, string cwd)
    {
        TitleText.Text = title;
        _headerCwd = cwd;
        var hasWorkspace = cwd.Length > 0;
        WorkspaceText.Text = hasWorkspace ? Sessions.FolderName(cwd) : "";
        WorkspaceText.Visibility = WorkspaceSeparator.Visibility = hasWorkspace ? Visibility.Visible : Visibility.Collapsed;
        Breadcrumb.Cursor = hasWorkspace ? Cursors.Hand : Cursors.Arrow;
        Breadcrumb.ToolTip = hasWorkspace ? $"{cwd}\n点击复制路径" : null;
        if (!hasWorkspace) CopyPathHint.Visibility = Visibility.Collapsed;
    }

    private async void OnBreadcrumbClick(object sender, MouseButtonEventArgs e)
    {
        if (string.IsNullOrEmpty(_headerCwd)) return;
        try
        {
            Clipboard.SetText(_headerCwd);
            var version = ++_copyHintVersion;
            CopyPathHint.Visibility = Visibility.Visible;
            await Task.Delay(1500);
            if (_copyHintVersion == version) CopyPathHint.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 剪贴板被占用时忽略提示
        }
    }

    private void ShowHint(string message)
    {
        EmptyHint.Text = message;
        EmptyHintOverlay.Visibility = Visibility.Visible;
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();
        _collapsedArchiveSearch.Clear();
        _archivedLimit = 50;
        _searchLimit = MaxSearchResults;
        RenderCurrent();
    }

    private void UpdatePlaceholder()
    {
        var empty = Filter.Text.Length == 0;
        if (SearchPlaceholder is not null)
        {
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        }
        if (ClearFilterButton is not null)
        {
            ClearFilterButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        Filter.Text = "";
        Filter.Focus();
    }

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

    private void OnNewShell(object sender, RoutedEventArgs e)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        OpenShell(home);
    }

    private void OpenShell(string cwd)
    {
        var key = Terminal.OpenShell(cwd);
        if (key.Length == 0) return;
        SelectTemporaryTerminal(key, cwd, "终端");
        ScrollSidebarToTop();
    }

    private void SelectTemporaryTerminal(string key, string cwd, string title)
    {
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        _activeKey = key;
        _activeFile = null;
        _activeCwd = key.StartsWith("new:", StringComparison.Ordinal) ? cwd : null;
        SetHeader(title, cwd);
        RefreshUi(force: true);
    }

    /// 丢掉缓存并按磁盘现状异步重画侧栏，不动终端。
    private void Refresh()
    {
        _vms.Clear();
        _wsRowVms.Clear();
        _indexedWorkspaces = null;
        // 与 _vms 同步失效，否则工具终端列表会继续绑定清空前的旧 VM。
        _lastUtilityKeys.Clear();
        Sessions.ClearCache();
        _signature = "";
        InvalidateSessionScan();
        RefreshUi(force: true, scheduleDiskReload: true);
    }

    private void ScrollSidebarToTop()
    {
        if (WorkspaceList.Template?.FindName("PART_ScrollViewer", WorkspaceList) is ScrollViewer sv)
            sv.ScrollToTop();
    }

    private void OnToggleArchivedView(object sender, RoutedEventArgs e)
    {
        _showArchived = ShowArchivedToggle.IsChecked == true;
        _archivedLimit = 50;
        RenderCurrent();
        ScrollSidebarToTop();
    }

    private void OnLoadMoreRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LoadMoreRowVm row }) return;
        e.Handled = true;
        if (row.IsArchived)
        {
            _archivedLimit += 100;
            RenderCurrent();
            return;
        }
        if (row.IsMoreWorkspaces)
        {
            _workspacePageLimit += 50;
            RenderCurrent();
            return;
        }
        if (row.IsMoreSearch)
        {
            _searchLimit += 60;
            RenderCurrent();
            return;
        }
        if (row.WorkspaceCwd is { Length: > 0 } cwd)
        {
            var current = _workspaceLimits.GetValueOrDefault(cwd, DefaultSessionsPerWorkspace);
            _workspaceLimits[cwd] = current + 40;
            if (Filter.Text.Trim().Length > 0) _searchLimit += 40;
            RenderCurrent();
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

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.B)
        {
            if (Keyboard.FocusedElement is DependencyObject focused && InsideTerminal(focused)) return;
            e.Handled = true;
            SetSidebarOpen(SideColumn.Width.Value < 1);
        }
    }

    private void OnToggleSidebar(object sender, RoutedEventArgs e)
    {
        SetSidebarOpen(SideColumn.Width.Value < 1);
    }

    private void SetSidebarOpen(bool open)
    {
        if (open)
        {
            SideColumn.MinWidth = 150;
            SideColumn.Width = new GridLength(_savedSidebarWidth >= 150 ? _savedSidebarWidth : 345);
            Splitter.Visibility = Visibility.Visible;
            ToggleSidebar.ToolTip = "隐藏侧栏（Ctrl+B）";
        }
        else
        {
            if (SideColumn.Width.Value >= 150) _savedSidebarWidth = SideColumn.Width.Value;
            SideColumn.MinWidth = 0;
            SideColumn.Width = new GridLength(0);
            Splitter.Visibility = Visibility.Collapsed;
            ToggleSidebar.ToolTip = "显示侧栏（Ctrl+B）";
        }
    }

    /// 网页版「重启服务」的等价物：把开着的终端逐个关掉再按原会话重开。
    /// 必须串行，一次拉起一堆 pi 会把机器拖死。
    private async void OnRestartAllTerminals(object sender, RoutedEventArgs e)
    {
        var targets = Terminal.CaptureRestartTargets();
        if (targets.Count == 0)
        {
            ShowHint("现在没有开着的终端。");
            return;
        }

        var busy = targets.Count(target => Terminal.IsWorking(target.Key));
        if (busy > 0)
        {
            var answer = MessageBox.Show(
                this,
                $"有 {busy} 个终端正在干活，重启会打断它们。已经落盘的消息不会丢，正在生成的那条会丢。\n\n继续？",
                "重启终端",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.OK) return;
        }

        RestartAllMenuItem.IsEnabled = false;
        try
        {
            RestartAllMenuItem.Header = "正在关闭全部终端…";
            var closed = await Task.WhenAll(targets.Select(target => Terminal.CloseAndWaitAsync(target.Key)));
            var skipped = 0;
            for (var index = 0; index < targets.Count && IsVisible; index++)
            {
                RestartAllMenuItem.Header = $"正在重启终端 {index + 1}/{targets.Count}…";
                var target = targets[index];
                if (!closed[index] || Terminal.GetTag(target.Key) != null)
                {
                    skipped++;
                    continue;
                }
                var nextKey = target.Kind == TerminalKind.Shell
                    ? Terminal.OpenShell(target.Cwd, activate: target.WasActive)
                    : Terminal.OpenSession(target.SessionFile, target.Cwd, activate: target.WasActive, createdByMcp: target.CreatedByMcp);
                if (target.WasActive && nextKey.Length > 0)
                {
                    _activeKey = nextKey;
                    _activeFile = IsTempKey(nextKey) ? null : nextKey;
                    EmptyHintOverlay.Visibility = Visibility.Collapsed;
                }

                var startWait = Stopwatch.StartNew();
                while (IsVisible && nextKey.Length > 0 && Terminal.IsStarting(nextKey) && startWait.Elapsed < TimeSpan.FromSeconds(4))
                    await Task.Delay(100);
                if (index + 1 < targets.Count)
                    await Task.Delay(200);
            }
            if (skipped > 0 && IsVisible) MessageBox.Show(this, $"有 {skipped} 个终端未确认关闭，已跳过重启。", "重启终端");
        }
        finally
        {
            RestartAllMenuItem.Header = "重启全部终端";
            RestartAllMenuItem.IsEnabled = true;
        }
        if (!IsVisible) return;
        if (_activeKey is { Length: > 0 } active && Terminal.ActivateKey(active))
            Terminal.FocusActive();
        Refresh();
    }

    private static bool IsTempKey(string key) =>
        key.StartsWith("new:", StringComparison.Ordinal)
        || key.StartsWith("shell:", StringComparison.Ordinal)
        || key.StartsWith("update:", StringComparison.Ordinal)
        || key.StartsWith("check:", StringComparison.Ordinal);

    private void OnAddWorkspace(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择文件夹，新建工作区并开会话" };
        if (!string.IsNullOrEmpty(_activeCwd) && Directory.Exists(_activeCwd))
        {
            dialog.InitialDirectory = _activeCwd;
        }
        if (dialog.ShowDialog(this) != true) return;
        OpenTerminal(null, dialog.FolderName, "新会话");
    }

    private void OnWorkspaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_showArchived || InsideButton(e.OriginalSource)) return;
        _dragStart = e.GetPosition(this);
    }

    private void OnWorkspaceMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragStart is null || _isDragging) return;
        if (InsideButton(e.OriginalSource)) return;
        if (sender is not FrameworkElement { DataContext: WorkspaceRowVm workspace }) return;

        var delta = e.GetPosition(this) - _dragStart.Value;
        if (Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance * 1.5) return;

        _dragStart = null;
        _isDragging = true;
        try
        {
            DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(DataFormats.UnicodeText, workspace.Cwd), DragDropEffects.Move);
        }
        finally
        {
            _isDragging = false;
            RefreshUi(force: true);
        }
    }

    private void OnWorkspaceDragOver(object sender, DragEventArgs e)
    {
        if (_showArchived || sender is not Border border || border.DataContext is not WorkspaceRowVm target) return;
        if (!e.Data.GetDataPresent(DataFormats.UnicodeText)) return;
        var fromCwd = e.Data.GetData(DataFormats.UnicodeText) as string;
        if (string.IsNullOrEmpty(fromCwd) || string.Equals(fromCwd, target.Cwd, StringComparison.OrdinalIgnoreCase))
        {
            border.BorderThickness = new Thickness(0);
            return;
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        var pos = e.GetPosition(border);
        var after = pos.Y > border.ActualHeight / 2;
        border.BorderBrush = (Brush)FindResource("Accent");
        border.BorderThickness = after ? new Thickness(0, 0, 0, 2) : new Thickness(0, 2, 0, 0);
    }

    private void OnWorkspaceRowChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Border border) border.ClearValue(Border.BorderThicknessProperty);
    }

    private void OnWorkspaceDragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border border) border.BorderThickness = new Thickness(0);
    }

    private void OnWorkspaceDrop(object sender, DragEventArgs e)
    {
        if (_showArchived || sender is not Border border || border.DataContext is not WorkspaceRowVm target) return;
        var pos = e.GetPosition(border);
        var after = pos.Y > border.ActualHeight / 2;
        border.BorderThickness = new Thickness(0);
        if (!e.Data.GetDataPresent(DataFormats.UnicodeText)) return;
        var fromCwd = e.Data.GetData(DataFormats.UnicodeText) as string;
        if (string.IsNullOrEmpty(fromCwd)) return;
        e.Handled = true;
        MoveWorkspace(fromCwd, target.Cwd, after);
    }

    private void MoveWorkspace(string fromCwd, string toCwd, bool after)
    {
        if (string.Equals(fromCwd, toCwd, StringComparison.OrdinalIgnoreCase)) return;
        var order = OrderedWorkspaces().Select(w => w.Cwd).ToList();
        var from = order.FindIndex(c => string.Equals(c, fromCwd, StringComparison.OrdinalIgnoreCase));
        if (from < 0) return;
        order.RemoveAt(from);
        var to = order.FindIndex(c => string.Equals(c, toCwd, StringComparison.OrdinalIgnoreCase));
        if (to < 0) to = order.Count - 1;
        if (after) to += 1;
        to = Math.Clamp(to, 0, order.Count);
        order.Insert(to, fromCwd);
        _workOrder = order;
        _hasCustomWorkOrder = true;
        SaveWindow();
    }

    private void OnWorkspaceClick(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        if (InsideButton(e.OriginalSource)) return;
        if (sender is not FrameworkElement { DataContext: WorkspaceRowVm workspace }) return;
        if (!_showArchived && Filter.Text.Trim().Length > 0) return;
        if (!_showArchived) _activeCwd = workspace.Cwd;
        var collapsed = _showArchived ? CollapsedArchiveWorkspaces : _collapsed;
        if (!collapsed.Remove(workspace.Cwd)) collapsed.Add(workspace.Cwd);
        RenderCurrent();
    }

    private void OnWorkspaceShell(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WorkspaceRowVm workspace }) return;
        e.Handled = true;
        OpenShell(workspace.Cwd);
    }

    private void OnWorkspaceNew(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WorkspaceRowVm workspace }) return;
        e.Handled = true;
        OpenTerminal(null, workspace.Cwd, "新会话");
    }

    private static WorkspaceRowVm? MenuWorkspace(object sender) =>
        (sender as MenuItem)?.Parent is ContextMenu { PlacementTarget: FrameworkElement { DataContext: WorkspaceRowVm workspace } }
            ? workspace
            : null;

    private List<SessionItem> WorkspaceSessions(string cwd) =>
        _loaded.FirstOrDefault(ws => string.Equals(ws.Cwd, cwd, StringComparison.OrdinalIgnoreCase))?.Sessions.ToList()
        ?? new List<SessionItem>();

    private void OnWorkspaceContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: WorkspaceRowVm workspace } } menu) return;
        var sessions = WorkspaceSessions(workspace.Cwd);
        var archived = Sessions.SnapshotArchived();
        var folderExists = Directory.Exists(workspace.Cwd);
        foreach (var item in menu.Items)
        {
            if (item is not MenuItem mi) continue;
            switch (mi.Tag)
            {
                case "NeedsFolder":
                    mi.IsEnabled = folderExists;
                    break;
                case "ToggleArchive":
                    mi.Header = _showArchived ? "取消归档整个工作区" : "归档整个工作区";
                    mi.IsEnabled = _showArchived
                        ? sessions.Any(s => archived.Contains(s.File))
                        : sessions.Any(s => !archived.Contains(s.File));
                    break;
                case "Delete":
                    mi.IsEnabled = sessions.Count > 0;
                    break;
            }
        }
    }

    private void OnWorkspaceMenuNew(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is { } workspace) OpenTerminal(null, workspace.Cwd, "新会话");
    }

    private void OnWorkspaceMenuShell(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is { } workspace) OpenShell(workspace.Cwd);
    }

    private void OnWorkspaceMenuReveal(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is not { } workspace) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{workspace.Cwd}\"") { UseShellExecute = true });
        }
        catch (Win32Exception error)
        {
            ShowHint("无法打开文件夹：" + error.Message);
        }
    }

    private void OnWorkspaceMenuCopyPath(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is not { } workspace) return;
        try
        {
            Clipboard.SetText(workspace.Cwd);
            ShowHint("已复制：" + workspace.Cwd);
        }
        catch (Exception error)
        {
            ShowHint("复制失败：" + error.Message);
        }
    }

    private void OnWorkspaceMenuArchive(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is not { } workspace) return;
        var sessions = WorkspaceSessions(workspace.Cwd);
        if (_showArchived)
        {
            if (Sessions.UnarchiveMany(sessions.Select(s => s.File)) == 0 && sessions.Any(s => Sessions.IsArchived(s.File)))
                MessageBox.Show(this, "保存归档索引失败，请检查文件权限或日志。", "归档状态未保存");
            RefreshUi(force: true);
            return;
        }

        // 和单条归档一致：开着终端的会话不归档，留在列表里。
        if (!ConfirmTerminalSnapshot()) return;
        var open = Terminal.OpenSessionFiles();
        var pending = sessions.Where(s => !Sessions.IsArchived(s.File)).ToList();
        var targets = pending.Where(s => !open.Contains(s.File)).ToList();
        var archivedCount = Sessions.ArchiveMany(targets);
        if (archivedCount == 0 && targets.Count > 0)
            MessageBox.Show(this, "保存归档索引失败，请检查文件权限或日志。", "归档状态未保存");
        RefreshUi(force: true);
        var skipped = pending.Count - targets.Count;
        if (skipped > 0)
            MessageBox.Show(this,
                $"已归档 {archivedCount} 个会话。\n\n{skipped} 个会话的终端仍开着，已跳过；关闭终端后可再次归档。",
                "归档工作区", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnWorkspaceMenuDelete(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is not { } workspace) return;
        if (!ConfirmTerminalSnapshot()) return;
        var sessions = WorkspaceSessions(workspace.Cwd);
        var open = Terminal.OpenSessionFiles();

        // 在确认框弹出前记下长度和修改时间，确认期间文件有新写入的会话会在删除时被跳过。
        var candidates = new List<Sessions.DeleteCandidate>();
        foreach (var session in sessions)
        {
            if (open.Contains(session.File)) continue;
            try
            {
                var fi = new FileInfo(session.File);
                if (fi.Exists) candidates.Add(new Sessions.DeleteCandidate(session.File, fi.Length, fi.LastWriteTimeUtc));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        var skippedOpen = sessions.Count(s => open.Contains(s.File));
        if (candidates.Count == 0)
        {
            MessageBox.Show(this,
                skippedOpen > 0 ? "这个工作区的会话都还开着终端，请先关闭后再删除。" : "这个工作区没有可删除的会话文件。",
                "无法删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var archivedSet = Sessions.SnapshotArchived();
        var archivedCount = candidates.Count(c => archivedSet.Contains(c.File));
        var message = $"确定要永久删除工作区「{workspace.Name}」的 {candidates.Count} 个会话吗？"
            + (archivedCount > 0 ? $"（其中 {archivedCount} 个已归档）" : "")
            + "\n\n会话记录文件将被直接删除，此操作无法撤销。项目文件夹本身不会被删除：\n"
            + workspace.Cwd;
        if (skippedOpen > 0) message += $"\n\n另有 {skippedOpen} 个会话的终端仍开着，将被跳过。";
        if (MessageBox.Show(this, message, "永久删除工作区的会话", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        // 确认后实时复核，跳过确认期间被重新打开的会话。
        if (!ConfirmTerminalSnapshot()) return;
        var freshOpen = Terminal.OpenSessionFiles();
        var safe = candidates.Where(c => !freshOpen.Contains(c.File)).ToList();
        var (removed, deleted, skippedChanged, failed) = Sessions.DeleteManyPermanently(safe);
        ForgetRemovedSessions(removed);

        var skipped = skippedOpen + (candidates.Count - safe.Count) + skippedChanged;
        var parts = new List<string> { $"已永久删除 {deleted} 个会话" };
        if (skipped > 0) parts.Add($"跳过 {skipped} 个已打开或发生变化的会话");
        if (failed > 0) parts.Add($"{failed} 个删除失败");
        var summary = string.Join("，", parts) + "。";
        if (skipped > 0 || failed > 0)
            MessageBox.Show(this, summary, "永久删除工作区的会话", MessageBoxButton.OK, MessageBoxImage.Information);
        else if (_activeKey is null)
            ShowHint(summary);
    }

    private void OnSessionClick(object sender, MouseButtonEventArgs e)
    {
        if (InsideButton(e.OriginalSource)) return;
        if (sender is not FrameworkElement { DataContext: SessionVm session }) return;
        if (session.External && session.File is { } file && Terminal.HasExternalLive(file))
        {
            new SessionHistory(file, session.Caption) { Owner = this }.Show();
            return;
        }
        if (Filter.IsKeyboardFocusWithin && IsActive) Keyboard.ClearFocus();
        if (string.Equals(session.Key, _activeKey, StringComparison.OrdinalIgnoreCase) && Terminal.IsOpen(session.Key))
            Terminal.FocusActive(renewFocus: true);
        if (session.IsPending)
        {
            if (Terminal.ActivateKey(session.Key)) SelectTemporaryTerminal(session.Key, session.Cwd, session.Caption);
            return;
        }
        OpenTerminal(session.File, session.Cwd, session.Caption);
    }

    private void OnSessionStopClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SessionVm session }) return;
        e.Handled = true;
        CloseSession(session);
    }

    private void CloseSession(SessionVm session)
    {
        var tracked = Terminal.IsOpen(session.Key) || Terminal.IsStarting(session.Key);
        if (!tracked && session.File is { } extFile)
        {
            var externals = Terminal.ExternalTermsFor(extFile);
            if (externals.Count > 0)
            {
                var detail = string.Join("\n", externals.Select(e => $"• tag {e.Tag[..8]}（PID {e.Pid}，{(e.WorkingSince is not null ? "工作中" : "空闲")}）"));
                var warnText = externals.Any(e => e.WorkingSince is not null)
                    ? $"该会话存在正在工作的后台未托管 Pi 进程：\n{detail}\n\n强行终止会打断正在执行的任务，确定要终止吗？"
                    : $"该会话存在后台未托管 Pi 进程：\n{detail}\n\n确定要终止这些后台进程吗？";
                if (MessageBox.Show(this, warnText, "终止后台未托管 Pi", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
                {
                    var result = Terminal.RevalidateExternalsBeforeOpen(extFile, externals);
                    if (result != ExternalTakeoverResult.Clear)
                    {
                        var reason = result switch
                        {
                            ExternalTakeoverResult.HasLiveWindow => "检测到其他宿主、终端窗口或待恢复记录，未发送退出请求。请在原面板关闭该终端。",
                            ExternalTakeoverResult.KillFailed => "未能在 1.5 秒内确认退出。请稍后查看会话状态，或在原终端停止任务。",
                            _ => "进程状态已变化或无法核实，请刷新后重试。",
                        };
                        MessageBox.Show(this, reason, "后台会话");
                    }
                    RefreshUi(force: true);
                }
                return;
            }
        }
        if (tracked && !Terminal.CloseKey(session.Key))
        {
            MessageBox.Show(this, "终端服务未收到关闭请求，请重新连接后再试。", "关闭失败");
            return;
        }
        if (string.Equals(_activeKey, session.Key, StringComparison.OrdinalIgnoreCase)
            || (session.File is not null && string.Equals(_activeFile, session.File, StringComparison.OrdinalIgnoreCase)))
        {
            _activeKey = null;
            _activeFile = null;
            SetHeader("未打开会话", "");
            ShowHint(session.IsPending ? "终端已关闭。" : "终端已关闭，点左侧会话可继续。");
        }
        RefreshUi(force: true);
    }

    private void OnSessionContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: SessionVm session } } menu) return;
        foreach (var item in menu.Items)
        {
            if (item is MenuItem { Tag: "History" } history)
                history.Visibility = session.File is null ? Visibility.Collapsed : Visibility.Visible;
            if (item is MenuItem { Tag: "ToggleArchive" } mi)
            {
                mi.Header = session.Archived ? "取消归档" : "归档会话";
                break;
            }
        }
    }

    private void OnSessionArchiveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SessionVm session }) return;
        e.Handled = true;
        ToggleArchiveSession(session);
    }

    private void ToggleArchiveSession(SessionVm session)
    {
        if (session.File is not { } file)
        {
            CloseSession(session);
            return;
        }
        var nextArchived = !Sessions.IsArchived(file);
        if (!Sessions.SetArchived(file, nextArchived, session.UpdatedAt))
            MessageBox.Show(this, "保存归档索引失败，请检查文件权限或日志。", "归档状态未保存");
        RefreshUi(force: true);
    }

    private void DeleteSessionPermanently(SessionVm session)
    {
        if (session.File is not { } file)
        {
            CloseSession(session);
            return;
        }
        if (Terminal.OpenSessionFiles().Contains(file))
        {
            MessageBox.Show(this, "该会话仍有正在运行或关闭中的 Pi 终端/后台进程，请先关闭后再永久删除。", "无法删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        long? expectedLen = null;
        DateTime? expectedMtimeUtc = null;
        try
        {
            var fi = new FileInfo(file);
            if (fi.Exists)
            {
                expectedLen = fi.Length;
                expectedMtimeUtc = fi.LastWriteTimeUtc;
            }
        }
        catch
        {
        }
        if (expectedLen is null || expectedMtimeUtc is null)
        {
            MessageBox.Show(this, "无法读取文件信息，请刷新会话列表后重试。", "取消删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var answer = MessageBox.Show(
            this,
            $"确定要永久删除会话「{session.Caption}」吗？\n\n磁盘文件将被直接删除，此操作无法撤销：\n{file}",
            "永久删除会话",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;

        // 确认后再次实时复核（含文件长度与写入时间），防止弹框期间被外部进程修改或重新打开。
        if (!ConfirmTerminalSnapshot()) return;
        if (Terminal.OpenSessionFiles().Contains(file))
        {
            MessageBox.Show(this, "该会话刚被重新打开或仍在运行中，已取消永久删除。", "取消删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Sessions.DeletePermanently(file, expectedLen, expectedMtimeUtc);
            _indexedWorkspaces = null;
            foreach (var ws in _loaded)
                ws.Sessions.RemoveAll(s => string.Equals(s.File, file, StringComparison.OrdinalIgnoreCase));
            _loaded.RemoveAll(ws => ws.Sessions.Count == 0);
            _vms.Remove(file);
            if (string.Equals(_activeFile, file, StringComparison.OrdinalIgnoreCase))
            {
                _activeKey = null;
                _activeFile = null;
                SetHeader("未打开会话", "");
                ShowHint("会话已永久删除。");
            }
            InvalidateSessionScan();
            RefreshUi(force: true, scheduleDiskReload: true);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"删除失败：{error.Message}", "Pi 面板", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static SessionVm? MenuSession(object sender) =>
        (sender as MenuItem)?.Parent is ContextMenu { PlacementTarget: FrameworkElement { DataContext: SessionVm session } }
            ? session
            : null;

    private void OnSessionMenuHistory(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is { File: { } file } session)
            new SessionHistory(file, session.Caption) { Owner = this }.Show();
    }

    private void OnSessionMenuRestart(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        var nextKey = Terminal.RestartKey(session.Key);
        if (nextKey is not { Length: > 0 })
        {
            // 没开着就没有可重启的，当成「打开」处理
            if (session.IsPending)
            {
                Terminal.ActivateKey(session.Key);
                EmptyHintOverlay.Visibility = Visibility.Collapsed;
                return;
            }
            OpenTerminal(session.File, session.Cwd, session.Caption);
            return;
        }

        _activeKey = nextKey;
        _activeFile = IsTempKey(nextKey) ? null : nextKey;
        _activeCwd = session.Cwd;
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        SetHeader(session.Caption, session.Cwd);
        RefreshUi(force: true);
    }

    private void OnSessionMenuClose(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        CloseSession(session);
    }

    private void OnSessionMenuArchive(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        ToggleArchiveSession(session);
    }

    private void OnSessionMenuDelete(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        DeleteSessionPermanently(session);
    }

    private void OnSessionMenuCopyPath(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        if (session.File is not { } text) return;
        try
        {
            Clipboard.SetText(text);
            ShowHint("已复制：" + text);
        }
        catch (Exception error)
        {
            ShowHint("复制失败：" + error.Message);
        }
    }

    private void OpenTerminal(string? sessionFile, string cwd, string title)
    {
        var alreadyOpen = sessionFile is not null && (Terminal.IsOpen(sessionFile) || Terminal.IsStarting(sessionFile));
        if (!alreadyOpen && !Directory.Exists(cwd))
        {
            MessageBox.Show(this, $"工作区目录不存在或已被移动：\n{cwd}", "无法打开会话", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!alreadyOpen && sessionFile is not null)
        {
            if (!File.Exists(sessionFile))
            {
                MessageBox.Show(this, $"会话文件不存在：\n{sessionFile}", "无法打开会话", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshUi(force: true, scheduleDiskReload: true);
                return;
            }
            if (!Sessions.HasValidSessionHeader(sessionFile))
            {
                MessageBox.Show(
                    this,
                    $"该会话文件缺少有效的 Pi 会话头（首行不是 session 记录），Pi CLI 无法直接加载：\n{sessionFile}\n\n请检查原文件是否被截断或移至旧版 sessions-trash。",
                    "会话文件异常",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }
        if (sessionFile is not null && !alreadyOpen)
        {
            var check = Terminal.RevalidateExternalsBeforeOpen(sessionFile);
            if (check is ExternalTakeoverResult.HasLiveWindow or ExternalTakeoverResult.UnknownError or ExternalTakeoverResult.KillFailed)
            {
                var msg = check switch
                {
                    ExternalTakeoverResult.HasLiveWindow => "检测到该会话仍存在活跃的 Windows Terminal 窗口，已阻止重复打开以避免写坏会话文件。",
                    ExternalTakeoverResult.KillFailed => "旧后台 Pi 进程未能在限时内退出，已阻止重复打开以避免写坏会话文件。",
                    _ => "暂时无法确认后台终端状态，为避免重复打开写坏会话文件，请稍后重试。",
                };
                MessageBox.Show(this, msg, "无法安全打开会话", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (check is ExternalTakeoverResult.HasWorking or ExternalTakeoverResult.HasIdle)
            {
                var busy = Terminal.ExternalTermsFor(sessionFile);
                var desc = string.Join("\n", busy.Select(e => $"• tag {e.Tag[..8]}（PID {e.Pid}，{(e.WorkingSince is null ? "空闲" : "工作中")}）"));
                var answer = MessageBox.Show(
                    this,
                    $"该会话已在后台运行：\n{desc}\n\n是否先终止后台进程并在当前窗口重新打开？\n（选「否」则保持后台继续运行）",
                    "后台会话已打开",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;
                var retry = Terminal.RevalidateExternalsBeforeOpen(sessionFile, busy);
                if (retry != ExternalTakeoverResult.Clear)
                {
                    MessageBox.Show(this, "接管旧后台进程未完成（窗口重新出现或进程尚未退出），已取消打开。", "无法安全打开会话", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
        }
        var key = Terminal.OpenSession(sessionFile, cwd);
        if (key.Length == 0) return;
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        _activeCwd = cwd;
        _activeKey = key;
        _activeFile = sessionFile;
        _collapsed.Remove(cwd);
        SetHeader(title, cwd);
        RefreshUi(force: true);
    }

    private static bool InsideButton(object? source)
    {
        var element = source as DependencyObject;
        while (element is not null)
        {
            if (element is Button) return true;
            element = GetParentSafe(element);
        }
        return false;
    }

    private static bool InsideTerminal(DependencyObject? source)
    {
        var element = source;
        while (element is not null)
        {
            if (element is TerminalHost or TerminalView) return true;
            element = GetParentSafe(element);
        }
        return false;
    }

    private static DependencyObject? GetParentSafe(DependencyObject element) =>
        element is Visual or Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);

    private void OnExitAndCloseAll(object sender, RoutedEventArgs e)
    {
        var live = Terminal.OpenKeys()
            .Where(key => Terminal.IsOpen(key) || Terminal.IsStarting(key))
            .ToList();
        if (live.Count > 0)
        {
            var busy = live.Count(key => Terminal.IsWorking(key));
            var prompt = busy > 0
                ? $"当前有 {live.Count} 个打开的终端（其中 {busy} 个正在工作中）。退出并关闭全部终端会直接结束它们，未落盘的生成内容会丢失。\n\n继续？"
                : $"当前有 {live.Count} 个打开的终端，确定要全部关闭并退出 Pi 面板吗？";
            if (MessageBox.Show(this, prompt, "退出并关闭全部终端", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
        }
        Terminal.CloseAllOnExit = true;
        Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!Terminal.CloseAllOnExit)
        {
            Terminal.SyncWindows();
            var (detachedOk, detachError, fallback) = Terminal.DetachAll(_activeKey);
            if (!detachedOk)
            {
                e.Cancel = true;
                MessageBox.Show(this, detachError ?? "脱离后台终端失败，已取消关闭以保护运行中的终端。", "保护运行中的终端", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (DesktopRebuild.IsRequested && fallback.Length > 0)
            {
                try
                {
                    DesktopRebuild.SaveSessions(new RebuildSessions(fallback, _activeFile));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    e.Cancel = true;
                    TerminalWindow.Log($"写重开会话列表失败：{error.Message}");
                    MessageBox.Show(this, error.Message, "无法保存重开会话列表", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
        }
        SaveWindow();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        CancelPendingFocusRestore();
        _hostCommands?.Dispose();
        DisposeSessionsWatcher();
        _watchDebounce.Stop();
        _refresh.Stop();
        _clock.Stop();
        Sessions.FlushAll();
        if (Terminal.CloseAllOnExit) Terminal.Shutdown();
        else Terminal.DetachAll(_activeKey);
        base.OnClosed(e);
    }

    private async Task<HostCommandResult> HandleHostCommand(HostCommandRequest req)
    {
        var action = (req.Action ?? "").Trim().ToLowerInvariant();
        if (action == "list_state")
        {
            Terminal.SyncWindows();
            return new HostCommandResult
            {
                Ok = true,
                Action = "list_state",
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        if (action == "open_session")
        {
            SessionItem? matchedSession = null;
            string? resolvedFile = null;

            if (!string.IsNullOrWhiteSpace(req.SessionFile))
            {
                var fullPath = Path.GetFullPath(req.SessionFile.Trim());
                if (!File.Exists(fullPath))
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"session_file_not_found: {fullPath}" };
                }
                if (!Sessions.HasValidSessionHeader(fullPath))
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"invalid_session_header: {fullPath}" };
                }
                resolvedFile = fullPath;
                matchedSession = _loaded
                    .SelectMany(w => w.Sessions)
                    .FirstOrDefault(s => string.Equals(s.File, fullPath, StringComparison.OrdinalIgnoreCase))
                    ?? Sessions.Load()
                        .SelectMany(w => w.Sessions)
                        .FirstOrDefault(s => string.Equals(s.File, fullPath, StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                var targetId = req.SessionId.Trim();
                var allSessions = _loaded.SelectMany(w => w.Sessions).ToList();
                matchedSession = MatchSessionById(allSessions, targetId, out var ambiguous);
                if (ambiguous)
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"ambiguous_session_id: {targetId}" };
                }
                if (matchedSession is null)
                {
                    allSessions = Sessions.Load().SelectMany(w => w.Sessions).ToList();
                    matchedSession = MatchSessionById(allSessions, targetId, out ambiguous);
                    if (ambiguous)
                    {
                        return new HostCommandResult { Ok = false, Action = "open_session", Error = $"ambiguous_session_id: {targetId}" };
                    }
                }
                if (matchedSession is null)
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"session_not_found: {targetId}" };
                }
                if (!Sessions.HasValidSessionHeader(matchedSession.File))
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"invalid_session_header: {matchedSession.File}" };
                }
                resolvedFile = matchedSession.File;
            }

            var rawCwd = !string.IsNullOrWhiteSpace(req.Cwd) ? req.Cwd!.Trim() : matchedSession?.Cwd;
            if (string.IsNullOrWhiteSpace(rawCwd) || !Directory.Exists(rawCwd))
            {
                return new HostCommandResult { Ok = false, Action = "open_session", Error = $"cwd_not_found: {rawCwd ?? ""}" };
            }

            var cwd = Path.GetFullPath(rawCwd);
            var activate = req.Activate ?? false;
            var alreadyOpen = resolvedFile is not null && (Terminal.IsOpen(resolvedFile) || Terminal.IsStarting(resolvedFile));
            if (resolvedFile is not null && !alreadyOpen)
            {
                var check = Terminal.RevalidateExternalsBeforeOpen(resolvedFile);
                if (check != ExternalTakeoverResult.Clear)
                {
                    var err = check switch
                    {
                        ExternalTakeoverResult.HasIdle => "session_has_idle_orphan",
                        ExternalTakeoverResult.HasWorking => "session_has_working_orphan",
                        ExternalTakeoverResult.HasLiveWindow => "session_has_live_window",
                        ExternalTakeoverResult.KillFailed => "orphan_kill_failed",
                        _ => "external_state_unknown",
                    };
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = err };
                }
            }
            var key = Terminal.OpenSession(resolvedFile, cwd, activate, createdByMcp: resolvedFile is null || Sessions.IsCreatedByMcp(resolvedFile));
            if (key.Length == 0)
            {
                return new HostCommandResult { Ok = false, Action = "open_session", Error = "open_failed" };
            }

            if (activate)
            {
                _collapsed.Remove(cwd);
                EmptyHintOverlay.Visibility = Visibility.Collapsed;
                _activeCwd = cwd;
                _activeKey = key;
                _activeFile = resolvedFile;
                SetHeader(matchedSession?.Caption ?? "新会话", cwd);
            }
            RefreshUi(force: true);

            return new HostCommandResult
            {
                Ok = true,
                Action = "open_session",
                Key = key,
                Tag = Terminal.GetTag(key),
                Cwd = cwd,
                SessionFile = resolvedFile,
                SessionId = matchedSession?.Id,
                Activated = activate,
                AlreadyOpen = alreadyOpen,
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        if (action is "focus_session" or "close_session")
        {
            string? resolvedFile = null;
            if (!string.IsNullOrWhiteSpace(req.SessionFile))
            {
                resolvedFile = Path.GetFullPath(req.SessionFile.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                var targetId = req.SessionId.Trim();
                var matched = MatchSessionById(_loaded.SelectMany(w => w.Sessions).ToList(), targetId, out var ambiguous);
                if (!ambiguous && matched is null)
                    matched = MatchSessionById(Sessions.Load().SelectMany(w => w.Sessions).ToList(), targetId, out _);
                resolvedFile = matched?.File;
            }

            var foundKey = Terminal.FindKeyByTarget(req.Tag, req.Key, resolvedFile);
            if (foundKey is null)
            {
                var err = !string.IsNullOrWhiteSpace(req.Tag) ? "target_changed" : "session_not_open";
                return new HostCommandResult { Ok = false, Action = action, Error = err };
            }

            Terminal.TryGetWindowInfo(foundKey, out var tag, out var cwd, out var sessionFile, out _, out _, out _);

            if (action == "focus_session")
            {
                if (!Terminal.ActivateKey(foundKey))
                {
                    return new HostCommandResult { Ok = false, Action = "focus_session", Error = "activate_failed" };
                }
                EmptyHintOverlay.Visibility = Visibility.Collapsed;
                _activeKey = foundKey;
                _activeFile = sessionFile;
                _activeCwd = cwd;
                var title = sessionFile is null
                    ? "新会话"
                    : (_loaded.SelectMany(w => w.Sessions).FirstOrDefault(s => string.Equals(s.File, sessionFile, StringComparison.OrdinalIgnoreCase))?.Caption
                        ?? Path.GetFileNameWithoutExtension(sessionFile));
                SetHeader(title, cwd);
                RefreshUi(force: true);

                return new HostCommandResult
                {
                    Ok = true,
                    Action = "focus_session",
                    Key = foundKey,
                    Tag = tag,
                    Cwd = cwd,
                    SessionFile = sessionFile,
                    Activated = true,
                    ActiveKey = _activeKey,
                };
            }

            if (!Terminal.IsCreatedByMcp(foundKey))
            {
                return new HostCommandResult
                {
                    Ok = false,
                    Action = "close_session",
                    Error = "cannot_close_user_session: only sessions created by MCP can be closed via MCP",
                    Key = foundKey,
                    Tag = tag,
                    Cwd = cwd,
                    SessionFile = sessionFile ?? resolvedFile,
                };
            }

            if (!await Terminal.CloseAndWaitAsync(foundKey))
                return new HostCommandResult { Ok = false, Action = action, Error = "close_not_confirmed" };
            if (string.Equals(_activeKey, foundKey, StringComparison.OrdinalIgnoreCase)
                || (sessionFile is not null && string.Equals(_activeFile, sessionFile, StringComparison.OrdinalIgnoreCase)))
            {
                _activeKey = null;
                _activeFile = null;
                SetHeader("未打开会话", "");
                ShowHint(sessionFile is null ? "终端已关闭。" : "终端已关闭，点左侧会话可继续。");
            }

            var targetFile = sessionFile ?? resolvedFile;
            if (targetFile is not null) Sessions.MarkCreatedByMcp(targetFile);
            bool? archivedState = null;
            if (req.Archive == true && targetFile is not null)
            {
                DateTime? updatedAt = null;
                try { if (File.Exists(targetFile)) updatedAt = File.GetLastWriteTimeUtc(targetFile); } catch { }
                if (!Sessions.SetArchived(targetFile, true, updatedAt))
                {
                    RefreshUi(force: true);
                    return new HostCommandResult
                    {
                        Ok = false,
                        Action = "close_session",
                        Error = "archive_save_failed",
                        Key = foundKey,
                        Tag = tag,
                        Cwd = cwd,
                        SessionFile = targetFile,
                        ActiveKey = _activeKey,
                        OpenCount = Terminal.OpenKeys().Count(),
                    };
                }
                archivedState = true;
            }
            RefreshUi(force: true);

            return new HostCommandResult
            {
                Ok = true,
                Action = "close_session",
                Key = foundKey,
                Tag = tag,
                Cwd = cwd,
                SessionFile = targetFile,
                Archived = archivedState,
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        if (action == "archive_session")
        {
            var archive = req.Archive ?? true;
            string? resolvedFile = null;
            if (!string.IsNullOrWhiteSpace(req.SessionFile))
            {
                resolvedFile = Path.GetFullPath(req.SessionFile.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                var targetId = req.SessionId.Trim();
                var matched = MatchSessionById(_loaded.SelectMany(w => w.Sessions).ToList(), targetId, out var ambiguous);
                if (ambiguous)
                    return new HostCommandResult { Ok = false, Action = "archive_session", Error = $"ambiguous_session_id: {targetId}" };
                if (matched is null)
                {
                    matched = MatchSessionById(Sessions.Load().SelectMany(w => w.Sessions).ToList(), targetId, out ambiguous);
                    if (ambiguous)
                        return new HostCommandResult { Ok = false, Action = "archive_session", Error = $"ambiguous_session_id: {targetId}" };
                }
                resolvedFile = matched?.File;
            }

            var foundKey = Terminal.FindKeyByTarget(req.Tag, req.Key, resolvedFile);
            if (foundKey is null && (!string.IsNullOrWhiteSpace(req.Tag)
                || (!string.IsNullOrWhiteSpace(req.Key) && !string.Equals(req.Key, resolvedFile, StringComparison.OrdinalIgnoreCase))))
                return new HostCommandResult { Ok = false, Action = action, Error = "target_changed" };
            string? liveTag = null;
            string? liveCwd = null;
            string? liveFile = null;
            if (foundKey is not null)
                Terminal.TryGetWindowInfo(foundKey, out liveTag, out liveCwd, out liveFile, out _, out _, out _);

            var targetFile = resolvedFile ?? liveFile;
            if (string.IsNullOrWhiteSpace(targetFile))
            {
                return new HostCommandResult { Ok = false, Action = "archive_session", Error = "session_not_found" };
            }

            var ownedByMcp = foundKey is not null
                ? Terminal.IsCreatedByMcp(foundKey)
                : Sessions.IsCreatedByMcp(targetFile);
            if (!ownedByMcp)
            {
                return new HostCommandResult
                {
                    Ok = false,
                    Action = "archive_session",
                    Error = "cannot_archive_user_session: only sessions created by MCP can be archived via MCP",
                    Key = foundKey,
                    Tag = liveTag,
                    Cwd = liveCwd,
                    SessionFile = targetFile,
                };
            }

            if (archive && foundKey is not null)
            {
                if (!await Terminal.CloseAndWaitAsync(foundKey))
                    return new HostCommandResult { Ok = false, Action = action, Error = "close_not_confirmed" };
                Sessions.MarkCreatedByMcp(targetFile);
                if (string.Equals(_activeKey, foundKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_activeFile, targetFile, StringComparison.OrdinalIgnoreCase))
                {
                    _activeKey = null;
                    _activeFile = null;
                    SetHeader("未打开会话", "");
                    ShowHint("会话已关闭并归档。");
                }
            }

            DateTime? updatedAt = null;
            try { if (File.Exists(targetFile)) updatedAt = File.GetLastWriteTimeUtc(targetFile); } catch { }
            if (!Sessions.SetArchived(targetFile, archive, updatedAt))
            {
                RefreshUi(force: true);
                return new HostCommandResult { Ok = false, Action = "archive_session", Error = "archive_save_failed", SessionFile = targetFile };
            }
            RefreshUi(force: true);

            return new HostCommandResult
            {
                Ok = true,
                Action = "archive_session",
                Key = foundKey,
                Tag = liveTag,
                Cwd = liveCwd,
                SessionFile = targetFile,
                Archived = archive,
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        return new HostCommandResult
        {
            Ok = false,
            Action = req.Action,
            Error = $"unsupported_action: {req.Action ?? ""}",
        };
    }

    private static SessionItem? MatchSessionById(List<SessionItem> sessions, string targetId, out bool ambiguous)
    {
        ambiguous = false;
        var exact = sessions.FirstOrDefault(s => string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        if (targetId.Length >= 8)
        {
            var suffixMatches = sessions
                .Where(s => s.Id.EndsWith(targetId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (suffixMatches.Count == 1) return suffixMatches[0];
            if (suffixMatches.Count > 1) ambiguous = true;
        }
        return null;
    }
}
