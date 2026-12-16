#if CONPTY_PREVIEW
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace PiDesk;

internal class TerminalView : Grid
{
    private readonly WebView2 _browser = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(12, 12, 12) };
    private bool _ready;
    private bool _disposed;
    private bool _focusRequested;
    private int _fontSize = 12;
    protected int Columns { get; private set; } = 120;
    protected int Rows { get; private set; } = 36;
    protected int Generation { get; set; }
    protected event Action<string>? Input;
    protected event Action? Resized;
    protected event Action? Resync;
    protected event Action<string>? ViewError;
    internal int TerminalPoints => _fontSize;

    protected TerminalView()
    {
        Children.Add(_browser);
        Loaded += InitializeBrowser;
    }

    private async void InitializeBrowser(object sender, RoutedEventArgs e)
    {
        Loaded -= InitializeBrowser;
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(App.Storage, "webview"));
            if (_disposed) return;
            await _browser.EnsureCoreWebView2Async(env);
            if (_disposed) return;
            var core = _browser.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.SetVirtualHostNameToFolderMapping("terminal.invalid", Path.Combine(AppContext.BaseDirectory, "web"), CoreWebView2HostResourceAccessKind.Deny);
            const string page = "https://terminal.invalid/terminal.html";
            core.NavigationStarting += (_, args) => args.Cancel = args.Uri != page;
            core.NavigationCompleted += (_, args) => { if (!args.IsSuccess) ViewError?.Invoke($"终端页面加载失败（{args.WebErrorStatus}）。"); };
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.WebMessageReceived += Receive;
            core.ProcessFailed += (_, args) => ViewError?.Invoke($"终端视图异常（{args.ProcessFailedKind}）。请重新打开预览面板。");
            core.Navigate(page);
        }
        catch (Exception error) { ViewError?.Invoke($"无法启动 WebView2 终端。{error.Message}"); }
    }

    private void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || args.Source != "https://terminal.invalid/terminal.html") return;
        using var doc = JsonDocument.Parse(args.WebMessageAsJson);
        var msg = doc.RootElement;
        var op = msg.GetProperty("op").GetString();
        if (msg.TryGetProperty("generation", out var id) && id.GetInt32() != Generation) return;
        switch (op)
        {
            case "ready":
            case "size":
                Columns = Math.Clamp(msg.GetProperty("cols").GetInt32(), 2, 1000);
                Rows = Math.Clamp(msg.GetProperty("rows").GetInt32(), 1, 1000);
                if (op == "ready")
                {
                    _ready = true;
                    SetTerminalFontSize(_fontSize);
                    Resync?.Invoke();
                    if (_focusRequested) FocusInput();
                }
                else if (_ready) Resized?.Invoke();
                break;
            case "font":
                _fontSize = msg.GetProperty("points").GetInt32();
                break;
            case "input": Input?.Invoke(msg.GetProperty("data").GetString()!); break;
            case "resync": Resync?.Invoke(); break;
            case "copy":
            case "paste":
                try
                {
                    if (op == "copy") Clipboard.SetText(msg.GetProperty("data").GetString()!);
                    else if (Clipboard.ContainsText()) Post(new { op, generation = Generation, data = Clipboard.GetText() });
                }
                catch (COMException error) { TerminalWindow.Log($"剪贴板正在使用中。{error.Message}"); }
                break;
        }
    }

    private void Post(object message)
    {
        if (_ready && !_disposed) _browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    internal void SetTerminalFontSize(int points)
    {
        _fontSize = Math.Clamp(points, 7, 36);
        Post(new { op = "font", points = _fontSize });
    }

    protected void Display(string json)
    {
        if (_ready && !_disposed) _browser.CoreWebView2.PostWebMessageAsJson(json);
    }

    protected void ClearDisplay() => Post(new { op = "output", generation = -1, reset = true, data = "" });

    protected void FocusInput()
    {
        _focusRequested = true;
        if (!_ready || _disposed || !IsVisible || Window.GetWindow(this)?.IsActive != true) return;
        _browser.Focus();
        Post(new { op = "focus" });
        _focusRequested = false;
    }

    protected void CancelFocus() => _focusRequested = false;

    protected void DisposeView()
    {
        if (_disposed) return;
        _disposed = true;
        _browser.Dispose();
    }
}
#endif
