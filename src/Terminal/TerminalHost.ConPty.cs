using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace PiDesk;

internal sealed partial class TerminalHost
{
    private readonly Dictionary<string, BrokerClient> _owners = new();
    private readonly HashSet<BrokerClient> _clients = new();
    private BrokerClient? _current;
    private bool _disposed;
    private TerminalView _view = null!;
    private string? _selectedTag;
    private static string ActivePath => Path.Combine(App.Storage, "active-tag");

    internal void AttachView(TerminalView view)
    {
        _view = view;
        view.Input += data =>
        {
            if (_active is not { Handle: 0 } active || _hostMinimized) return;
            if (!Send(active.Tag, new { op = "input", tag = active.Tag, data }))
                Alert?.Invoke("终端暂时无法接收输入，请检查当前输入内容。");
        };
        view.Resized += ResizeSelected;
        view.Resync += Subscribe;
        view.SnapshotRequested += RequestSelectedSnapshot;
        view.ClipboardError += message => Alert?.Invoke(message);
        view.ViewError += message => StartFailed?.Invoke(_active?.Key ?? "", message);
    }

    public async Task<(int Count, string? ActiveKey)> ConnectAndRestoreAsync()
    {
        var legacy = ReattachDetached();
        string? last = null;
        try { if (File.Exists(ActivePath)) last = File.ReadAllText(ActivePath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { TerminalWindow.Log(error.Message); }
        try
        {
            var endpoints = await Task.Run(BrokerEndpoint.Discover);
            foreach (var endpoint in endpoints)
            {
                var current = endpoint == endpoints[0];
                try
                {
                    var client = await Task.Run(() => endpoint.ConnectAsync(current));
                    if (client == null) continue;
                    if (_disposed) { client.Dispose(); return (0, null); }
                    AttachClient(client, current);
                }
                catch (Exception ex) { TerminalWindow.Log($"终端服务接入失败。{ex.Message}"); }
            }
            if (_current == null) throw new IOException("当前版本的终端服务未运行，请检查 Node.js 和运行文件。");
        }
        catch (Exception ex) { if (!_disposed) StartFailed?.Invoke("", ex.Message); }
        if (_disposed) return (0, null);
        SyncWindows();
        var selected = _windows.Values.FirstOrDefault(w => w.Tag == last)?.Key;
        return (_windows.Count, selected ?? legacy.ActiveKey ?? _windows.Keys.FirstOrDefault());
    }

    private void AttachClient(BrokerClient client, bool current)
    {
        if (!current && client.Items.GetArrayLength() == 0) { client.Dispose(); return; }
        if (current) _current = client;
        _clients.Add(client);
        foreach (var item in client.Items.EnumerateArray())
        {
            var tag = item.GetProperty("tag").GetString()!;
            _owners[tag] = client;
            var tracked = _windows.Values.Concat(_closing).FirstOrDefault(w => w.Tag == tag);
            if (tracked != null)
            {
                tracked.Ready = true;
                if (_closing.Contains(tracked)) client.Send(new { op = "close", tag });
                continue;
            }
            var file = ReadTermStatus(tag)?.File;
            if (!File.Exists(file)) file = item.GetProperty("sessionFile").GetString();
            var key = file ?? item.GetProperty("key").GetString()!;
            if (_windows.ContainsKey(key)) key = $"new:{tag}";
            _windows.Add(key, new TerminalWindow(key, item.GetProperty("cwd").GetString()!,
                Enum.Parse<TerminalKind>(item.GetProperty("kind").GetString()!), file, tag, item.GetProperty("startedAt").GetDateTime())
            {
                CreatedByMcp = item.GetProperty("createdByMcp").GetBoolean(), Ready = true,
            });
        }
        client.Start(Dispatcher, Dispatch, Reconnect);
    }

    private async void Reconnect(BrokerClient previous)
    {
        if (_disposed || !_clients.Remove(previous)) return;
        var current = previous == _current;
        if (current) _current = null;
        previous.Dispose();
        var tags = _owners.Where(pair => pair.Value == previous).Select(pair => pair.Key).ToHashSet();
        foreach (var delay in new[] { 0, 200, 800, 2000 })
        {
            await Task.Delay(delay);
            if (_disposed) return;
            try
            {
                var client = await Task.Run(() => previous.Endpoint.ConnectAsync(false));
                if (client == null) continue;
                if (_disposed) { client.Dispose(); return; }
                AttachClient(client, current);
                foreach (var tag in tags.Where(tag => _owners.GetValueOrDefault(tag) == previous))
                {
                    _owners.Remove(tag);
                    var missing = _windows.Values.Concat(_closing).FirstOrDefault(w => w.Tag == tag);
                    if (missing == null) continue;
                    missing.BrokerExited = true;
                    if (!_closing.Remove(missing)) CloseKey(missing.Key);
                }
                if (_selectedTag != null && tags.Contains(_selectedTag)) Subscribe();
                SyncWindows();
                return;
            }
            catch (Exception ex) { TerminalWindow.Log($"重连终端服务失败。{ex.Message}"); }
        }
        if (!_disposed) Alert?.Invoke("未能重新连接终端服务。请重新打开 PiDesk，核对终端状态。");
    }

    private void Dispatch(JsonElement msg, string line)
    {
        if (_disposed) return;
        var tag = msg.GetProperty("tag").GetString();
        var op = msg.GetProperty("op").GetString();
        if (op == "output")
        {
            if (!_hostMinimized && _active?.Tag == tag && msg.GetProperty("generation").GetInt32() == _view.Generation) _view.Display(line);
            return;
        }
        var window = _windows.Values.Concat(_closing).FirstOrDefault(w => w.Tag == tag);
        if (window is null) return;
        if (op == "opened") window.Ready = true;
        if (op == "close_failed")
        {
            if (_closing.Remove(window))
            {
                var pending = _windows.Values.FirstOrDefault(w => w.WaitForCloseTag == tag);
                var selected = pending != null && pending == _active;
                if (pending != null) CloseKey(pending.Key);
                _windows.TryAdd(window.Key, window);
                if (selected) ActivateKey(window.Key);
            }
            Alert?.Invoke($"关闭终端失败。{msg.GetProperty("message").GetString()}");
        }
        if (op is "exit" or "error")
        {
            if (_owners.Remove(window.Tag, out var owner) && owner != _current && !_owners.ContainsValue(owner))
            {
                _clients.Remove(owner);
                owner.Dispose();
            }
            window.BrokerExited = true;
            var selected = _active == window;
            if (!_closing.Remove(window)) CloseKey(window.Key);
            foreach (var waiting in _windows.Values.Where(w => w.WaitForCloseTag == tag).ToList()) Launch(waiting);
            if (op == "error")
            {
                var message = msg.GetProperty("message").GetString()!;
                if (selected) StartFailed?.Invoke(window.Key, message);
                else BackgroundStartFailed?.Invoke(message);
            }
        }
        PublishState();
    }

    private bool Send(string tag, object message) => !_disposed && _owners.TryGetValue(tag, out var client) && client.Send(message);

    private string OpenWindow(TerminalWindow window, bool activate = true)
    {
        window.PreserveBackground = !activate;
        _windows.Add(window.Key, window);
        if (IsClosing(window))
            window.WaitForCloseTag ??= _closing.First(w => string.Equals(w.SessionFile, window.SessionFile, StringComparison.OrdinalIgnoreCase)).Tag;
        else if (!Launch(window)) return "";
        if (activate) ActivateKey(window.Key);
        PublishState();
        return window.Key;
    }

    private bool Launch(TerminalWindow window)
    {
        try
        {
            var command = new List<string>();
            var env = new Dictionary<string, string?> { ["TERM"] = "xterm-256color", ["COLORTERM"] = "truecolor" };
            if (window.Kind == TerminalKind.Session) env["PI_HARDWARE_CURSOR"] = "1";
            window.AppendCommand(command, env);
            if (window.Kind == TerminalKind.Update) env["PI_OFFLINE"] = null;
            window.WaitForCloseTag = null;
            if (_current == null || !_current.Send(new { op = "open", tag = window.Tag, key = window.Key, cwd = window.Cwd, kind = window.Kind.ToString(),
                sessionFile = window.SessionFile, startedAt = window.StartedAt, createdByMcp = window.CreatedByMcp,
                exe = command[0], args = command.Skip(1), env, cols = _view.Columns, rows = _view.Rows }))
                throw new IOException("终端服务不可用，请重新打开 PiDesk。");
            _owners[window.Tag] = _current;
            if (_active == window) Subscribe();
            return true;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            window.BrokerExited = true;
            CloseKey(window.Key);
            if (window.PreserveBackground) BackgroundStartFailed?.Invoke(ex.Message);
            else StartFailed?.Invoke(window.Key, ex.Message);
            return false;
        }
    }

    private void CancelMouseGesture()
    {
        if (_view.MouseHeld && _selectedTag != null) Send(_selectedTag, new { op = "input", tag = _selectedTag, data = "\x1b[O" });
    }

    private void Subscribe()
    {
        var selected = !_hostMinimized && _active is { Handle: 0 } ? _active : null;
        if (_selectedTag != null && _selectedTag != selected?.Tag)
        {
            CancelMouseGesture();
            Send(_selectedTag, new { op = "select", tag = (string?)null });
        }
        _selectedTag = selected?.Tag;
        // 等页面应用字体和会话布局后再订阅，避免用启动占位尺寸缩放已有终端。
        _view.BeginSelection(_selectedTag, selected?.Kind == TerminalKind.Session);
    }

    private void RequestSelectedSnapshot()
    {
        if (_disposed || _hostMinimized || _active is not { Handle: 0, WaitForCloseTag: null } selected || selected.Tag != _selectedTag) return;
        if (!Send(selected.Tag, new { op = "select", tag = selected.Tag, generation = _view.Generation, cols = _view.Columns, rows = _view.Rows }))
            TerminalWindow.Log($"终端订阅未入队 generation={_view.Generation}");
    }

    public bool ActivateKey(string key)
    {
        if (!_windows.TryGetValue(key, out var window) || window.Exited) return false;
        if (_active == window)
        {
            if (window.Handle != IntPtr.Zero) ShowActive();
            else FocusActive();
            return true;
        }
        var previous = _active;
        SuspendFocusRecovery();
        _active = window;
        if (window.Handle == IntPtr.Zero)
        {
            Visibility = Visibility.Hidden;
            _view.ClearDisplay();
            _view.Visibility = Visibility.Visible;
        }
        else
        {
            _view.Visibility = Visibility.Hidden;
            window.NeedsInitialFocus = true;
            ShowActive(renewFocus: true);
        }
        if (previous != null) HideContainer(previous);
        Subscribe();
        PublishState();
        if (window.Handle == IntPtr.Zero) Dispatcher.InvokeAsync(() => FocusActive(), DispatcherPriority.Input);
        return true;
    }

    private void FocusConsole()
    {
        if (_hostMinimized || Keyboard.FocusedElement is TextBoxBase or System.Windows.Controls.MenuItem
            || Mouse.Captured is not null) return;
        _view.FocusInput();
    }

    private void ResizeSelected()
    {
        if (_active is { Handle: 0 } window && !_hostMinimized)
            Send(window.Tag, new { op = "resize", tag = window.Tag, cols = _view.Columns, rows = _view.Rows });
    }

    public void SetHostMinimized(bool minimized)
    {
        if (_hostMinimized == minimized) return;
        _hostMinimized = minimized;
        Subscribe();
        PublishState();
    }

    // 关闭命令入队后，等原实例退出再向 MCP 确认，避免失败时仍写入归档。
    public async Task<bool> CloseAndWaitAsync(string key)
    {
        if (!_windows.TryGetValue(key, out var window) || !CloseKey(key)) return false;
        var elapsed = Stopwatch.StartNew();
        while (_closing.Contains(window) && !window.Exited)
        {
            if (_disposed || elapsed.Elapsed >= TimeSpan.FromSeconds(5)) return false;
            await Task.Delay(40);
        }
        return !_disposed && (window.Exited || window.WaitForCloseTag != null) && !_windows.ContainsKey(key);
    }

    public bool CloseKey(string key)
    {
        if (!_windows.TryGetValue(key, out var window)) return false;
        if (window.WaitForCloseTag is null)
        {
            if (window.Handle != IntPtr.Zero)
            {
                if (!TryCloseWindow(window))
                {
                    _closing.Add(window);
                    _legacyCloseTimer.Start();
                }
            }
            else if (!window.Exited)
            {
                if (!Send(window.Tag, new { op = "close", tag = window.Tag })) return false;
                _closing.Add(window);
            }
        }
        _windows.Remove(key);
        if (_active == window)
        {
            HideActive();
            Subscribe();
            _view.ClearDisplay();
            _view.Visibility = Visibility.Hidden;
        }
        PublishState();
        return true;
    }

    public (bool Success, string? Error, RebuildSession[] Fallback) DetachAll(string? activeKey)
    {
        if (_disposed) return (true, null, []);
        var tag = _active?.Tag;
        var result = DetachLegacy(activeKey);
        if (!result.Success) return result;
        if (_clients.Count > 0)
        {
            try
            {
                var tmp = ActivePath + ".tmp";
                File.WriteAllText(tmp, tag ?? "");
                File.Move(tmp, ActivePath, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { TerminalWindow.Log($"未保存选中终端。{error.Message}"); }
        }
        Disconnect();
        return result;
    }

    public void Shutdown()
    {
        if (_disposed) return;
        foreach (var key in _windows.Keys.ToList()) CloseKey(key);
        Disconnect();
    }

    private void Disconnect()
    {
        if (_disposed) return;
        CancelMouseGesture();
        _disposed = true;
        _statusWatcher?.Dispose();
        _legacyCloseTimer.Stop();
        foreach (var client in _clients) client.Dispose();
        _clients.Clear();
        _owners.Clear();
        _view.DisposeView();
        PublishState(alive: false);
    }
}
