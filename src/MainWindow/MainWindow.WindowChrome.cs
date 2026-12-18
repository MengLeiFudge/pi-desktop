using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PiDesk;

public partial class MainWindow
{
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
}
