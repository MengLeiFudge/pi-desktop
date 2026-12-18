using System.ComponentModel;
using System.IO;
using System.Text.Json;

namespace PiDesk;

internal sealed partial class TerminalHost
{
    private (bool Success, string? Error, RebuildSession[] Fallback) DetachLegacy(string? activeKey)
    {
        if (!_windows.Values.Concat(_closing).Any(w => w.Handle != IntPtr.Zero))
            return (true, null, Array.Empty<RebuildSession>());

        if (!FlushClosing() && _closing.Any(w => w.Handle != IntPtr.Zero))
            return (false, "终端正在启动或关闭，请稍后再试。", Array.Empty<RebuildSession>());
        var existing = ReadDetachedForMerge();
        if (existing is null) return (false, "无法读取后台终端清单，请稍后再试。", Array.Empty<RebuildSession>());
        _legacyCloseTimer.Stop();
        HideActive();

        var detachedEntries = new List<DetachedTerminal>();
        var detachedWindows = new List<TerminalWindow>();
        var deadKeys = new List<string>();
        var failedTags = new List<string>();
        var fallbackRebuild = new List<RebuildSession>();

        var desktop = Native.GetDesktopWindow();
        static bool IsDetachedFromContainer(IntPtr h, IntPtr desk)
        {
            var parent = Native.GetParent(h);
            return parent == IntPtr.Zero || parent == desk;
        }

        foreach (var window in _windows.Values.ToList())
        {
            if (window.Handle == IntPtr.Zero) continue;
            var hwnd = window.Handle;
            if (hwnd != IntPtr.Zero && !window.Exited)
            {
                const uint hideFlags = Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW;
                Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, hideFlags);
                if (window.Container != IntPtr.Zero)
                    Native.SetWindowPos(window.Container, IntPtr.Zero, 0, 0, 0, 0, hideFlags);

                // 先趁 WS_CHILD 状态脱离父容器，再恢复顶层样式，避免 cross-process 所有者关系牵连销毁 WT 窗口。
                // 注意：WS_CHILD 状态下 SetParent(hwnd, NULL) 会把父窗口设为桌面，此时 GetParent 返回 GetDesktopWindow() 而非 0。
                for (var attempt = 0; attempt < 3 && !IsDetachedFromContainer(hwnd, desktop); attempt++)
                {
                    Native.SetParent(hwnd, IntPtr.Zero);
                    if (!IsDetachedFromContainer(hwnd, desktop)) Thread.Sleep(30);
                }

                if (!IsDetachedFromContainer(hwnd, desktop))
                {
                    TerminalWindow.Log($"错误：SetParent 脱离容器失败 tag={window.Tag} hwnd=0x{hwnd:X} parent=0x{Native.GetParent(hwnd):X}");
                    failedTags.Add(window.Tag);
                    Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, (hideFlags & ~Native.SWP_HIDEWINDOW) | Native.SWP_SHOWWINDOW);
                    continue;
                }
                var exStyle = (Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & ~Native.WS_EX_APPWINDOW) | Native.WS_EX_TOOLWINDOW;
                Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, exStyle);

                var style = (Native.GetWindowLong(hwnd, Native.GWL_STYLE) & ~(Native.WS_CHILD | Native.WS_VISIBLE)) | Native.WS_POPUP;
                Native.SetWindowLong(hwnd, Native.GWL_STYLE, style);

                Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED | Native.SWP_HIDEWINDOW);

                var stillOwned = Native.GetParent(hwnd) != IntPtr.Zero || Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero;
                if (stillOwned)
                {
                    TerminalWindow.Log($"错误：脱离失败，WT 仍关联父容器/所有者，中止关闭 tag={window.Tag} hwnd=0x{hwnd:X}");
                    failedTags.Add(window.Tag);
                    detachedWindows.Add(window);
                    continue;
                }

                detachedWindows.Add(window);
                detachedEntries.Add(new DetachedTerminal(
                    hwnd.ToInt64(), window.Tag, window.Key, window.Cwd, window.Kind, window.SessionFile, window.StartedAt, window.CreatedByMcp));
            }
            else
            {
                deadKeys.Add(window.Key);
                if (window.Kind == TerminalKind.Session && File.Exists(window.SessionFile))
                    fallbackRebuild.Add(new RebuildSession(window.SessionFile!, window.Cwd, window.Title));
            }
        }

        // 先合并任何既有未消费的 detached.json，防止多次尝试关闭互相覆盖；且任一项失败时回滚已脱离的窗口并保留 _windows。
        foreach (var item in detachedEntries) existing[item.Tag] = item;
        var merged = existing.Values;
        var saveFailed = failedTags.Count == 0 && merged.Count > 0 && !SaveDetachedState(new DetachedState(merged.ToArray(), activeKey));

        if (failedTags.Count > 0 || saveFailed)
        {
            foreach (var w in detachedWindows)
            {
                try
                {
                    if (w.Container != IntPtr.Zero)
                    {
                        Native.DestroyWindow(w.Container);
                        w.Container = IntPtr.Zero;
                    }
                    if (w.Handle != IntPtr.Zero && Native.IsWindow(w.Handle))
                        EmbedHandle(w, w.Handle);
                }
                catch (Exception error)
                {
                    TerminalWindow.Log($"取消关闭后回嵌终端失败 tag={w.Tag}：{error.Message}");
                    if (Native.IsWindow(w.Handle) && Native.GetParent(w.Handle) == IntPtr.Zero)
                    {
                        Native.SetWindowPos(w.Handle, IntPtr.Zero, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                        _windows.Remove(w.Key);
                    }
                }
            }
            if (activeKey is not null && _windows.ContainsKey(activeKey))
                ActivateKey(activeKey);
            var errMsg = failedTags.Count > 0
                ? $"有 {failedTags.Count} 个终端未能安全脱离主窗口，已中止关闭并保留运行中的终端。"
                : "保存后台保活终端清单（detached.json）失败，已中止关闭以保护运行中的终端。";
            return (false, errMsg, fallbackRebuild.ToArray());
        }

        if (merged.Count == 0)
            SaveDetachedState(null);

        foreach (var w in detachedWindows)
        {
            if (w.Container != IntPtr.Zero)
            {
                Native.DestroyWindow(w.Container);
                w.Container = IntPtr.Zero;
            }
            _windows.Remove(w.Key);
            TerminalWindow.Log($"脱离 Windows Terminal tag={w.Tag} hwnd=0x{w.Handle:X}");
        }
        foreach (var k in deadKeys) _windows.Remove(k);

        PublishState(alive: false);
        return (true, null, fallbackRebuild.ToArray());
    }

    private static Dictionary<string, DetachedTerminal>? ReadDetachedForMerge()
    {
        try
        {
            var state = JsonSerializer.Deserialize<DetachedState>(File.ReadAllText(DetachedPath));
            return state?.Terminals?.ToDictionary(item => item.Tag, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NullReferenceException)
        {
            TerminalWindow.Log($"读取后台终端清单失败：{error.Message}");
            return null;
        }
    }

    private (int Count, string? ActiveKey) ReattachDetached()
    {
        if (_surface == IntPtr.Zero || !File.Exists(DetachedPath)) return (0, null);

        DetachedState? state;
        try
        {
            state = JsonSerializer.Deserialize<DetachedState>(File.ReadAllText(DetachedPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 瞬时读取失败保留原清单，不销毁恢复入口。
            TerminalWindow.Log($"读取脱离终端状态失败（保留原文件以便重试）：{error.Message}");
            return (0, null);
        }
        catch (JsonException error)
        {
            TerminalWindow.Log($"脱离终端清单无法解析，保留原文件供恢复：{error.Message}");
            return (0, null);
        }

        if (state?.Terminals is not { Length: > 0 })
        {
            if (state?.Terminals is { Length: 0 }) DeleteFileQuiet(DetachedPath);
            return (0, null);
        }

        var remaining = new List<DetachedTerminal>();
        foreach (var item in state.Terminals)
        {
            if (item is null || !Guid.TryParseExact(item.Tag, "N", out _) || string.IsNullOrWhiteSpace(item.Key) || string.IsNullOrWhiteSpace(item.Cwd)) continue;
            var hwnd = TerminalWindow.ResolveLiveDetachedHandle(item.Hwnd, item.Tag);
            if (hwnd == IntPtr.Zero)
            {
                TerminalWindow.Log($"忽略已退出的脱离终端 tag={item.Tag}");
                continue;
            }
            if (_windows.TryGetValue(item.Key, out var tracked))
            {
                if (tracked.Tag != item.Tag) remaining.Add(item);
                continue;
            }

            var window = TerminalWindow.AttachExisting(
                item.Key, item.Cwd, item.Kind, item.SessionFile, item.Tag, item.StartedAt, hwnd, item.CreatedByMcp);
            try
            {
                EmbedHandle(window, hwnd);
                window.NeedsInitialFocus = true;
                _windows.Add(window.Key, window);
                TerminalWindow.Log($"重新接管 Windows Terminal tag={window.Tag} hwnd=0x{hwnd:X}");
            }
            catch (Win32Exception error)
            {
                TerminalWindow.Log($"重新接管失败（保留清单项） tag={item.Tag}（{error.NativeErrorCode}）：{error.Message}");
                remaining.Add(item);
            }
        }

        if (remaining.Count > 0)
            SaveDetachedState(new DetachedState(remaining.ToArray(), state.ActiveKey));
        else
            DeleteFileQuiet(DetachedPath);

        SyncWindows();

        string? resolvedActive = null;
        if (state.ActiveKey is { Length: > 0 } savedActive)
        {
            if (_windows.ContainsKey(savedActive))
                resolvedActive = savedActive;
            else
                resolvedActive = _windows.Values.FirstOrDefault(w =>
                    string.Equals(w.SessionFile, savedActive, StringComparison.OrdinalIgnoreCase))?.Key;
        }
        if (resolvedActive is null && _windows.Count > 0)
            resolvedActive = _windows.Keys.First();

        PublishState();
        return (_windows.Count, resolvedActive);
    }

    private static bool SaveDetachedState(DetachedState? state)
    {
        if (state is null)
        {
            DeleteFileQuiet(DetachedPath);
            return true;
        }
        try
        {
            var dir = Path.GetDirectoryName(DetachedPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = $"{DetachedPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, DetachedPath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TerminalWindow.Log($"保存脱离终端状态失败：{error.Message}");
            return false;
        }
    }
}
