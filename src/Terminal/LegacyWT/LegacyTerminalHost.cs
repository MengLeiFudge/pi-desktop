using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace PiDesk;

internal sealed partial class TerminalHost
{
    private readonly DispatcherTimer _legacyCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
    private static readonly bool TraceFocus = Environment.GetEnvironmentVariable("PI_DESK_TRACE_FOCUS") == "1";
    private readonly DispatcherTimer _inputHandoff = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private readonly DispatcherTimer _alignmentTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    // 连续改尺寸时 WT 只在停顿后同步一次，见 ResizeActive。
    private static readonly TimeSpan TerminalResizeQuiet = TimeSpan.FromMilliseconds(150);
    private readonly DispatcherTimer _terminalResizeTimer = new() { Interval = TerminalResizeQuiet };
    private long _lastTerminalResizeMs;
    // 用户拖动窗口边框期间（系统缩放循环内）不同步 WT 尺寸，松手后一次到位，见 SetInteractiveResize。
    private bool _interactiveResize;
    private readonly ResizeGrips _resizeGrips;
    private int _alignmentTicks;
    private IntPtr _surface;

    public TerminalHost()
    {
        _resizeGrips = new ResizeGrips(() => FocusActive());
        Focusable = true;
        Visibility = Visibility.Hidden;
        _legacyCloseTimer.Tick += (_, _) => PollLegacyClose();
        _inputHandoff.Tick += (_, _) =>
        {
            _inputHandoff.Stop();
            FocusActive();
        };
        _alignmentTimer.Tick += (_, _) =>
        {
            ResizeActive();
            if (!_inputHandoff.IsEnabled && EnsureActiveVisible() && _active is { NeedsInitialFocus: true } active && FocusActiveTerminal())
                active.NeedsInitialFocus = false;
            if (++_alignmentTicks >= (_active?.NeedsInitialFocus == true ? 24 : 6)) _alignmentTimer.Stop();
        };
        SizeChanged += (_, _) => ResizeActive();
        _terminalResizeTimer.Tick += (_, _) =>
        {
            _terminalResizeTimer.Stop();
            ResizeActive(immediate: true);
        };
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _surface = Native.CreateWindowEx(0, "STATIC", "", Native.SS_BLACKRECT | Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_CLIPCHILDREN,
            0, 0, 0, 0, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_surface == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        return new HandleRef(this, _surface);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (CloseAllOnExit) Shutdown();
        else DetachAll(_active?.Key);
        _surface = IntPtr.Zero;
        _resizeGrips.Reset();
        Native.DestroyWindow(hwnd.Handle);
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        ResizeActive();
    }

    private void PollLegacyClose()
    {
        _closing.RemoveAll(TryCloseWindow);
        foreach (var waiting in _windows.Values.Where(w => w.WaitForCloseTag != null && !IsClosing(w)).ToList())
            Launch(waiting);
        if (!_closing.Any(w => w.Handle != IntPtr.Zero && !w.CloseTimedOut)) _legacyCloseTimer.Stop();
    }

    private void EmbedHandle(TerminalWindow window, IntPtr hwnd)
    {
        var container = Native.CreateWindowEx(0, "STATIC", "",
            Native.SS_BLACKRECT | Native.WS_CHILD | Native.WS_CLIPCHILDREN | Native.WS_CLIPSIBLINGS,
            0, 0, 0, 0, _surface, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (container == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

        var origExStyle = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
        var origStyle = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
        try
        {
            var exStyle = origExStyle & ~Native.WS_EX_TOOLWINDOW;
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, exStyle);

            var style = (origStyle
                & ~(Native.WS_POPUP | Native.WS_OVERLAPPEDWINDOW | Native.WS_VISIBLE))
                | Native.WS_CHILD | Native.WS_CLIPSIBLINGS;
            if (Native.SetWindowLong(hwnd, Native.GWL_STYLE, style) == 0 && Marshal.GetLastWin32Error() != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            Native.SetParent(hwnd, container);
            var setParentError = Marshal.GetLastWin32Error();
            if (Native.GetParent(hwnd) != container)
                throw new Win32Exception(setParentError);

            if (!Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED | Native.SWP_SHOWWINDOW))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            window.Container = container;
        }
        catch
        {
            try
            {
                if (Native.IsWindow(hwnd))
                {
                    if (Native.GetParent(hwnd) == container)
                        Native.SetParent(hwnd, IntPtr.Zero);
                    Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, origExStyle);
                    Native.SetWindowLong(hwnd, Native.GWL_STYLE, origStyle);
                    Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                        Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
                }
            }
            catch
            {
            }
            if (!Native.IsWindow(hwnd) || Native.GetParent(hwnd) != container)
                Native.DestroyWindow(container);
            throw;
        }
    }

    private void ResizeActive(bool immediate = false)
    {
        if (_active is not { Handle: var hwnd, Container: var container }
            || hwnd == IntPtr.Zero || container == IntPtr.Zero || _surface == IntPtr.Zero) return;

        if (!Native.GetWindowRect(_surface, out var area)) return;
        var width = area.Right - area.Left;
        var height = area.Bottom - area.Top;
        if (width <= 0 || height <= 0) return;

        _resizeGrips.Update(_surface, width, height, ResizeGripThickness(area), WtTopResizeBand());
        const uint flags = Native.SWP_NOZORDER | Native.SWP_NOACTIVATE;
        if (!Native.GetWindowRect(container, out var containerRect) || !SameBounds(containerRect, area))
            Native.SetWindowPos(container, IntPtr.Zero, 0, 0, width, height, flags);

        if (Native.GetWindowRect(hwnd, out var actual) && SameBounds(actual, area)) return;

        var now = Environment.TickCount64;
        if (!immediate && _interactiveResize)
        {
            // 拖动中鼠标稍一停顿就会触发节流后的同步，Pi 随之整屏重排，文字反复跳动；改为松手后一次同步。
            _terminalResizeTimer.Stop();
            return;
        }
        if (!immediate && (_terminalResizeTimer.IsEnabled || now - _lastTerminalResizeMs < (long)TerminalResizeQuiet.TotalMilliseconds))
        {
            // 重新计时：持续变化时一直推迟，停顿或松手后由定时器补一次最终尺寸。
            _terminalResizeTimer.Stop();
            _terminalResizeTimer.Start();
            return;
        }
        _terminalResizeTimer.Stop();
        _lastTerminalResizeMs = now;
        // WT 启动时可能自行改动位置。跨进程用 SWP_ASYNCWINDOWPOS 避免在 RDP 下同步等待造成 UI 死锁。
        Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, width, height, flags | Native.SWP_ASYNCWINDOWPOS);
    }

    /// 未最大化时，终端区贴着窗口外边的各边需要 WindowChrome 调整边框宽度的抓手，见 ResizeGrips。
    private Native.RECT ResizeGripThickness(Native.RECT area)
    {
        var root = Native.GetAncestor(_surface, Native.GA_ROOT);
        if (root == IntPtr.Zero || Native.IsZoomed(root) || !Native.GetWindowRect(root, out var outer)
            || Window.GetWindow(this) is not { } window
            || System.Windows.Shell.WindowChrome.GetWindowChrome(window) is not { } chrome)
            return default;

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var border = chrome.ResizeBorderThickness;
        static int Grip(double dip, double scale, int gap) => Math.Max(0, (int)Math.Ceiling(dip * scale) - gap);
        return new Native.RECT
        {
            Left = Grip(border.Left, dpi.DpiScaleX, area.Left - outer.Left),
            Top = Grip(border.Top, dpi.DpiScaleY, area.Top - outer.Top),
            Right = Grip(border.Right, dpi.DpiScaleX, outer.Right - area.Right),
            Bottom = Grip(border.Bottom, dpi.DpiScaleY, outer.Bottom - area.Bottom),
        };
    }

    /// WT 把自身顶部这么高的一条报告为 HTTOP（与其 NonClientIslandWindow 的缩放把手高度相同），
    /// 嵌入后也不例外，需要用顶边挡板盖住。
    private int WtTopResizeBand()
    {
        var dpi = Native.GetDpiForWindow(_surface);
        if (dpi == 0) return 0;
        return Native.GetSystemMetricsForDpi(Native.SM_CYSIZEFRAME, dpi) + Native.GetSystemMetricsForDpi(Native.SM_CXPADDEDBORDER, dpi);
    }

    /// 由主窗口在 WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE 时调用。结束时立即把 WT 对齐到最终尺寸。
    public void SetInteractiveResize(bool active)
    {
        if (_interactiveResize == active) return;
        _interactiveResize = active;
        if (!active) ResizeActive(immediate: true);
    }

    private static bool SameBounds(Native.RECT a, Native.RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    public void FocusActive(bool renewFocus = false)
    {
        if (_active is { Handle: 0 })
        {
            FocusConsole();
            return;
        }
        if (_active is not { } active || Visibility != Visibility.Visible || !IsHostForeground()) return;
        if (_inputHandoff.IsEnabled) return;
        FocusActiveTerminal(renewFocus);
        if (!IsHostForeground() || _active != active) return;
        // WT 处理完激活消息后再核对一次，避免把激活过程中的瞬时焦点当作最终结果。
        active.NeedsInitialFocus = true;
        _alignmentTicks = 0;
        _alignmentTimer.Start();
    }

    public void SuspendFocusRecovery()
    {
        _view.CancelFocus();
        _inputHandoff.Stop();
        if (_active is not null) _active.NeedsInitialFocus = false;
        _alignmentTimer.Stop();
    }

    private bool IsHostForeground() => _surface != IntPtr.Zero &&
        Native.GetForegroundWindow() == Native.GetAncestor(_surface, Native.GA_ROOT);

    private static IntPtr FindInputSite(IntPtr hwnd)
    {
        var bridge = Native.FindWindowEx(hwnd, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
        return bridge == IntPtr.Zero ? IntPtr.Zero : Native.FindWindowEx(bridge, IntPtr.Zero, "Windows.UI.Input.InputSite.WindowClass", null);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        FocusActive();
    }

    private bool FocusActiveTerminal(bool renewFocus = false)
    {
        if (_active is not { Handle: var hwnd, Container: var container }
            || hwnd == IntPtr.Zero || container == IntPtr.Zero || _surface == IntPtr.Zero
            || Visibility != Visibility.Visible)
            return false;

        var root = Native.GetAncestor(_surface, Native.GA_ROOT);
        if (root == IntPtr.Zero || Native.GetForegroundWindow() != root)
            return false;

        if (Keyboard.FocusedElement is TextBoxBase
            or System.Windows.Controls.MenuItem
            or System.Windows.Controls.ContextMenu)
            return false;

        // 用户正拖着侧栏分隔条等控件时不抢焦点：跨线程 SetFocus 会让本线程丢掉鼠标捕获，拖动随之被取消。
        // 返回 false 让复核定时器稍后重试，松手后再把焦点交还终端。
        if (Mouse.Captured is not null || Native.GetCapture() != IntPtr.Zero)
            return false;

        var site = FindInputSite(hwnd);
        if (site == IntPtr.Zero || !Native.IsWindowVisible(site)) return false;
        var info = new Native.GuiThreadInfo { Size = Marshal.SizeOf<Native.GuiThreadInfo>() };
        bool HasInputFocus() => Native.GetGUIThreadInfo(0, ref info) && (info.Focus == site || Native.IsChild(site, info.Focus));
        var alreadyFocused = HasInputFocus();
        if (TraceFocus) TerminalWindow.Log($"焦点复核 tag={_active.Tag} foreground=0x{Native.GetForegroundWindow():X} outer=0x{hwnd:X} site=0x{site:X} focus=0x{info.Focus:X}");
        if (renewFocus)
        {
            // 多个 WT 共用输入线程。先让宿主接回焦点，给输入法处理失焦的时间，再聚焦新 InputSite。
            _inputHandoff.Start();
            Native.SetFocus(root);
            return false;
        }
        if (alreadyFocused) return true;
        // SetParent 已连接输入队列。重复 AttachThreadInput 会重置键盘状态。
        if (!IsHostForeground() || _active?.Handle != hwnd) return false;
        Native.SetFocus(site);
        var restored = IsHostForeground() && HasInputFocus();
        if (TraceFocus) TerminalWindow.Log($"跨线程对焦 tag={_active?.Tag} focus=0x{info.Focus:X} restored={restored}");
        return restored;
    }

    private bool EnsureActiveVisible()
    {
        if (_active is not { Handle: var hwnd, Container: var container } active || hwnd == IntPtr.Zero
            || container == IntPtr.Zero || !Native.IsWindowVisible(container) || Native.GetParent(hwnd) != container)
            return false;
        if (Native.IsWindowVisible(hwnd)) return true;

        // WT 可能在接管后才处理启动时的隐藏请求，此时容器可见但终端没有画面。
        const uint flags = Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW;
        var shown = Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, flags) && Native.IsWindowVisible(hwnd);
        TerminalWindow.Log($"恢复终端显示 tag={active.Tag} hwnd=0x{hwnd:X} visible={shown}");
        if (shown && IsHostForeground()) active.NeedsInitialFocus = true;
        return shown;
    }

    private void ShowActive(bool renewFocus = false)
    {
        if (_active is not { Handle: var hwnd, Container: var container }
            || hwnd == IntPtr.Zero || container == IntPtr.Zero) return;
        Visibility = Visibility.Visible;
        // 切换标签前必须先把新终端对齐到当前尺寸，否则显示时会闪出旧尺寸。
        ResizeActive(immediate: true);
        const uint flags = Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW;
        Native.SetWindowPos(container, IntPtr.Zero, 0, 0, 0, 0, flags);
        _resizeGrips.Raise();
        _alignmentTicks = 0;
        _alignmentTimer.Start();
        if (EnsureActiveVisible()) FocusActive(renewFocus);
    }

    private void HideActive()
    {
        SuspendFocusRecovery();
        if (_active is { } current)
        {
            current.NeedsInitialFocus = false;
            HideContainer(current);
        }
        Visibility = Visibility.Hidden;
        _active = null;
    }

    private static void HideContainer(TerminalWindow window)
    {
        if (window.Container != IntPtr.Zero)
            Native.SetWindowPos(window.Container, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
    }

    private static bool TryCloseWindow(TerminalWindow window)
    {
        var hwnd = window.Handle;
        if (hwnd == IntPtr.Zero) return window.Exited;
        if (window.Exited)
        {
            if (window.Container != IntPtr.Zero) Native.DestroyWindow(window.Container);
            return true;
        }
        if (window.CloseSent)
        {
            if (!window.CloseTimedOut && window.CloseSentAt is { } sentAt && DateTime.Now - sentAt >= TimeSpan.FromSeconds(15))
            {
                // 超时后改由低频轮询回收容器，窗口退出前保留所属会话记录。
                window.CloseTimedOut = true;
                TerminalWindow.Log($"警告：Windows Terminal 尚未响应关闭请求，等待退出 tag={window.Tag} hwnd=0x{hwnd:X}");
            }
            return false;
        }

        window.CloseSent = true;
        window.CloseSentAt = DateTime.Now;
        if (!Native.PostMessage(hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
            TerminalWindow.Log($"关闭 Windows Terminal 失败 tag={window.Tag}：{Marshal.GetLastWin32Error()}");
        return false;
    }
}
