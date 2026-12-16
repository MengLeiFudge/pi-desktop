#if CONPTY_PREVIEW
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace PiDesk;

internal sealed partial class TerminalHost
{
    private readonly Channel<string> _commands = Channel.CreateBounded<string>(2048);
    private NamedPipeClientStream? _pipe;
    private bool _disposed;
    private bool _resizing;
    private bool _online;
    private Task? _sending;
    private static string ActivePath => Path.Combine(App.Storage, "active-tag");

    public TerminalHost()
    {
        Visibility = Visibility.Hidden;
        Input += data => { if (_active is { } active) Send(new { op = "input", tag = active.Tag, data }); };
        Resized += ResizeSelected;
        Resync += Subscribe;
        ViewError += message => StartFailed?.Invoke(_active?.Key ?? "", message);
    }

    private static async Task<(NamedPipeClientStream, StreamReader, JsonElement)> ConnectAsync()
    {
        Directory.CreateDirectory(App.Storage);
        var path = Path.Combine(App.Storage, "broker.key");
        if (!File.Exists(path))
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            File.Move(tmp, path);
        }
        var token = File.ReadAllText(path);
        if (token.Length != 64) throw new IOException("终端服务密钥无效。");
        var name = "PiDesk-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..32];
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            try { await pipe.ConnectAsync(150); }
            catch (TimeoutException)
            {
                var script = Path.Combine(AppContext.BaseDirectory, "preview", "broker.mjs");
                if (!File.Exists(script)) throw new IOException($"未找到终端服务 {script}");
                var start = new ProcessStartInfo(Shell.ResolveNode() ?? "node.exe")
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(script)!,
                    ArgumentList = { script, App.Storage, name },
                };
                using var proc = Process.Start(start) ?? throw new IOException("无法启动终端服务。");
                await pipe.ConnectAsync(4000);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { op = "hello", token }) + "\n"), timeout.Token);
            var reader = new StreamReader(pipe, Encoding.UTF8, false, 32768, leaveOpen: true);
            using var list = JsonDocument.Parse(await reader.ReadLineAsync(timeout.Token) ?? throw new IOException("终端服务拒绝连接。"));
            return (pipe, reader, list.RootElement.GetProperty("items").Clone());
        }
        catch { pipe.Dispose(); throw; }
    }

    public async Task<(int Count, string? ActiveKey)> ConnectAndRestoreAsync()
    {
        try
        {
            var (pipe, reader, items) = await Task.Run(ConnectAsync);
            if (_disposed) { pipe.Dispose(); return (0, null); }
            _pipe = pipe;
            string? last = null;
            try { if (File.Exists(ActivePath)) last = File.ReadAllText(ActivePath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                TerminalWindow.Log($"未读取到上次选中的终端。{error.Message}");
            }
            string? selected = null;
            foreach (var item in items.EnumerateArray())
            {
                var tag = item.GetProperty("tag").GetString()!;
                var file = ReadTermStatus(tag)?.File;
                if (!File.Exists(file)) file = item.GetProperty("sessionFile").GetString();
                var key = file ?? item.GetProperty("key").GetString()!;
                var window = new TerminalWindow(key, item.GetProperty("cwd").GetString()!,
                    Enum.Parse<TerminalKind>(item.GetProperty("kind").GetString()!), file, tag, item.GetProperty("startedAt").GetDateTime())
                {
                    CreatedByMcp = item.GetProperty("createdByMcp").GetBoolean(), Ready = true,
                };
                if (_windows.ContainsKey(key)) window.Key = key = $"new:{tag}";
                _windows.Add(key, window);
                if (tag == last) selected = key;
            }
            _online = true;
            _sending = Task.Run(() => WriteCommands(pipe));
            _ = Task.Run(() => ReadEvents(reader));
            SyncWindows();
            return (_windows.Count, selected ?? _windows.Keys.FirstOrDefault());
        }
        catch (Exception ex)
        {
            _pipe?.Dispose();
            _online = false;
            if (_disposed) return (0, null);
            StartFailed?.Invoke("", $"无法连接后台终端。请确认已安装 Node.js，并重新打开预览版。\n{ex.Message}");
            return (0, null);
        }
    }

    private async Task WriteCommands(NamedPipeClientStream pipe)
    {
        try
        {
            await foreach (var line in _commands.Reader.ReadAllAsync())
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { pipe.Dispose(); }
    }

    private async Task ReadEvents(StreamReader reader)
    {
        try
        {
            using (reader)
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    using var doc = JsonDocument.Parse(line);
                    await Dispatcher.InvokeAsync(() => Dispatch(doc.RootElement, line), DispatcherPriority.Background);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonException or OperationCanceledException)
        {
            TerminalWindow.Log($"终端服务断开。{ex.Message}");
        }
        finally
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.BeginInvoke(() =>
            {
                _online = false;
                if (!_disposed) StartFailed?.Invoke(_active?.Key ?? "", "终端服务连接已断开。请重新打开预览版以接回终端。");
            });
        }
    }

    private void Dispatch(JsonElement msg, string line)
    {
        if (_disposed) return;
        var tag = msg.GetProperty("tag").GetString();
        var op = msg.GetProperty("op").GetString();
        if (op == "output")
        {
            if (!_hostMinimized && _active?.Tag == tag && msg.GetProperty("generation").GetInt32() == Generation) Display(line);
            return;
        }
        var window = _windows.Values.Concat(_closing).FirstOrDefault(w => w.Tag == tag);
        if (window is null) return;
        if (op == "opened") window.Ready = true;
        if (op == "close_failed")
        {
            if (_closing.Remove(window)) _windows.TryAdd(window.Key, window);
            Alert?.Invoke($"关闭终端失败。{msg.GetProperty("message").GetString()}");
        }
        if (op is "exit" or "error")
        {
            window.Exited = true;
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

    private bool Send(object message)
    {
        if (!_online || _disposed) return false;
        if (_commands.Writer.TryWrite(JsonSerializer.Serialize(message))) return true;
        BackgroundStartFailed?.Invoke("终端服务繁忙，请稍后再试。");
        return false;
    }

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
            if (!Send(new { op = "open", tag = window.Tag, key = window.Key, cwd = window.Cwd, kind = window.Kind.ToString(),
                sessionFile = window.SessionFile, startedAt = window.StartedAt, createdByMcp = window.CreatedByMcp,
                exe = command[0], args = command.Skip(1), env, cols = Columns, rows = Rows }))
                throw new IOException("终端服务不可用，请重新打开预览版。");
            return true;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            window.Exited = true;
            CloseKey(window.Key);
            if (window.PreserveBackground) BackgroundStartFailed?.Invoke(ex.Message);
            else StartFailed?.Invoke(window.Key, ex.Message);
            return false;
        }
    }

    private void Subscribe()
    {
        Generation++;
        Send(new { op = "select", tag = _hostMinimized ? null : _active?.Tag, generation = Generation, cols = Columns, rows = Rows });
    }

    public bool ActivateKey(string key)
    {
        if (!_windows.TryGetValue(key, out var window) || window.Exited || !_online) return false;
        if (_active != window)
        {
            _active = window;
            Visibility = Visibility.Visible;
            ClearDisplay();
            Subscribe();
            PublishState();
        }
        Dispatcher.InvokeAsync(() => FocusActive(), DispatcherPriority.Input);
        return true;
    }

    public void FocusActive(bool renewFocus = false)
    {
        if (_active is null || _hostMinimized || Keyboard.FocusedElement is TextBoxBase or System.Windows.Controls.MenuItem
            || Mouse.Captured is not null) return;
        FocusInput();
    }

    public void SuspendFocusRecovery() => CancelFocus();

    public void SetInteractiveResize(bool active)
    {
        _resizing = active;
        if (!active) ResizeSelected();
    }

    private void ResizeSelected()
    {
        if (_active is { } window && !_resizing && !_hostMinimized)
            Send(new { op = "resize", tag = window.Tag, cols = Columns, rows = Rows });
    }

    public void SetHostMinimized(bool minimized)
    {
        if (_hostMinimized == minimized) return;
        _hostMinimized = minimized;
        Subscribe();
        PublishState();
    }

    public void CloseKey(string key)
    {
        if (!_windows.TryGetValue(key, out var window)) return;
        if (!window.Exited && window.WaitForCloseTag is null)
        {
            if (!Send(new { op = "close", tag = window.Tag })) return;
            _closing.Add(window);
        }
        _windows.Remove(key);
        if (_active == window)
        {
            _active = null;
            Subscribe();
            ClearDisplay();
            Visibility = Visibility.Hidden;
        }
        PublishState();
    }

    private static bool TryCloseWindow(TerminalWindow window) => window.Exited;

    public (bool Success, string? Error, RebuildSession[] Fallback) DetachAll(string? activeKey)
    {
        if (!_disposed && _online)
        {
            try
            {
                var tmp = ActivePath + ".tmp";
                File.WriteAllText(tmp, _active?.Tag ?? "");
                File.Move(tmp, ActivePath, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { TerminalWindow.Log($"未保存选中终端。{error.Message}"); }
        }
        Disconnect();
        return (true, null, []);
    }

    public void Shutdown(bool clearDetached = false)
    {
        foreach (var key in _windows.Keys.ToList()) CloseKey(key);
        Disconnect();
    }

    private void Disconnect()
    {
        if (_disposed) return;
        _disposed = true;
        _commands.Writer.TryComplete();
        _sending?.Wait(1000);
        _pipe?.Dispose();
        DisposeView();
        PublishState(alive: false);
    }
}
#endif
