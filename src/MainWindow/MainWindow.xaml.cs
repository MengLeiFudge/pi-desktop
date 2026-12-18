using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace PiDesk;

public partial class MainWindow : Window
{
    private const string ChevronExpanded = "M 1.5,3.5 L 5,7 L 8.5,3.5";
    private const string ChevronCollapsed = "M 3.5,1.5 L 7,5 L 3.5,8.5";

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
    private readonly object _pendingChangesSync = new();
    private readonly HashSet<string> _pendingChangedPaths = new(StringComparer.OrdinalIgnoreCase);
    private int _pendingFullScan;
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
    private UiSignature _signature;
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
}
