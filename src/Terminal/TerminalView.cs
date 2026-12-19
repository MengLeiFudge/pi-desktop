using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace PiDesk;

internal class TerminalView : Grid
{
    private WebView2 _browser = CreateBrowser();
    private static WebView2 CreateBrowser() => new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(12, 12, 12) };
    private bool _ready;
    private bool _disposed;
    private bool _focusRequested;
    private bool _piSession;
    private string? _inputTag;
    private int _inputEpoch;
    private DateTime _lastRecovery;
    private int _fontSize = 12;
    internal int Columns { get; private set; } = 120;
    internal int Rows { get; private set; } = 36;
    internal int Generation { get; private set; }
    internal bool MouseHeld { get; private set; }
    internal event Action<string>? Input;
    internal event Action? Resized;
    internal event Action? Resync;
    internal event Action? SettingsRequested;
    internal event Action<string>? ViewError;
    internal event Action<string>? ActionError;
    internal int TerminalPoints => _fontSize;

    public TerminalView()
    {
        Children.Add(_browser);
        Loaded += InitializeBrowser;
    }

    private async void InitializeBrowser(object sender, RoutedEventArgs e)
    {
        Loaded -= InitializeBrowser;
        var browser = _browser;
        try
        {
            // 灰度抗锯齿避免深色背景上的粗体笔画出现彩色边缘。
            var options = new CoreWebView2EnvironmentOptions("--disable-lcd-text");
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(App.Storage, "webview"), options: options);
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
            core.ProcessFailed += (_, args) =>
            {
                if (args.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or
                    CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)) return;
                if (_disposed || browser != _browser) return;
                _ready = false;
                Dispatcher.BeginInvoke(() => RecoverBrowser(browser));
            };
            core.Navigate(page);
        }
        catch (Exception error) { ViewError?.Invoke($"无法启动 WebView2 终端。{error.Message}"); }
    }

    private void RecoverBrowser(WebView2 failed)
    {
        if (_disposed || failed != _browser) return;
        if (DateTime.UtcNow - _lastRecovery < TimeSpan.FromSeconds(10))
        {
            ViewError?.Invoke("终端视图连续异常，请重新打开 PiDesk。后台终端仍由独立服务托管。");
            return;
        }
        _lastRecovery = DateTime.UtcNow;
        _focusRequested = IsVisible && Window.GetWindow(this)?.IsActive == true;
        Children.Remove(failed);
        failed.Dispose();
        _browser = CreateBrowser();
        Children.Add(_browser);
        InitializeBrowser(this, new RoutedEventArgs());
    }

    private async void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || sender != _browser.CoreWebView2 || args.Source != "https://terminal.invalid/terminal.html") return;
        using var doc = JsonDocument.Parse(args.WebMessageAsJson);
        var msg = doc.RootElement;
        var op = msg.GetProperty("op").GetString();
        if (msg.TryGetProperty("inputEpoch", out var epoch) && (epoch.GetInt32() != _inputEpoch || _inputTag == null)) return;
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
            case "mouse":
            case "input":
                if (op == "mouse") MouseHeld = msg.GetProperty("held").GetBoolean();
                Input?.Invoke(msg.GetProperty("data").GetString()!);
                break;
            case "openLink":
                if (_piSession && msg.TryGetProperty("url", out var url)) OpenLink(url.GetString());
                break;
            case "settings": _ = Dispatcher.BeginInvoke(() => SettingsRequested?.Invoke()); break;
            case "resync": Resync?.Invoke(); break;
            case "copy":
            case "paste":
                try
                {
                    if (op == "copy") Clipboard.SetText(msg.GetProperty("data").GetString()!);
                    else if (Clipboard.GetDataObject() is { } clipboard)
                    {
                        var inputEpoch = _inputEpoch;
                        var data = await ReadPasteAsync(clipboard, _piSession);
                        if (inputEpoch == _inputEpoch && !string.IsNullOrEmpty(data)) Post(new { op, inputEpoch, data });
                    }
                }
                catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException)
                {
                    ActionError?.Invoke($"剪贴板操作失败。{error.Message}");
                }
                break;
        }
    }

    private void OpenLink(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.Host.Length == 0 || uri.UserInfo.Length != 0) return;
        try
        {
            using var browser = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ActionError?.Invoke($"无法打开网页。{error.Message}");
        }
    }

    private static string FormatPaths(IEnumerable<string> paths) =>
        " " + string.Join(" ", paths.Select(path => $"\"{path}\"")) + " ";

    private static async Task<string?> ReadPasteAsync(IDataObject clipboard, bool piSession)
    {
        if (piSession)
        {
            // 资源管理器复制的图片也可能带位图，优先使用原文件路径。
            if (clipboard.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
                return FormatPaths(paths);

            if (clipboard.GetData("PNG") is MemoryStream png && png.Length > 0)
            {
                var bytes = png.ToArray();
                return await SaveImageAsync(stream => stream.Write(bytes));
            }
            if (clipboard.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
            {
                var image = (BitmapSource)bitmap.GetAsFrozen();
                return await SaveImageAsync(stream =>
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    encoder.Save(stream);
                });
            }
        }
        return clipboard.GetData(DataFormats.UnicodeText) as string;
    }

    private static Task<string> SaveImageAsync(Action<Stream> write) => Task.Run(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"pi-clipboard-{Guid.NewGuid():D}.png");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try { write(stream); }
        catch
        {
            stream.Dispose();
            File.Delete(path);
            throw;
        }
        return FormatPaths([path]);
    });

    private void Post(object message)
    {
        if (_ready && !_disposed) _browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    internal void SetTerminalFontSize(int points)
    {
        _fontSize = Math.Clamp(points, 7, 36);
        Post(new { op = "font", points = _fontSize });
    }

    internal void BeginSelection(string? tag, bool piSession)
    {
        if (tag != _inputTag)
        {
            _inputEpoch++;
            MouseHeld = false;
        }
        _inputTag = tag;
        Generation++;
        _piSession = piSession;
        Post(new { op = "selection", generation = Generation, inputEpoch = tag == null ? -1 : _inputEpoch, piSession });
    }

    internal void Display(string json)
    {
        if (_ready && !_disposed) _browser.CoreWebView2.PostWebMessageAsJson(json);
    }

    internal void ClearDisplay() => Post(new { op = "output", generation = -1, reset = true, data = "" });

    internal void FocusInput()
    {
        _focusRequested = true;
        if (!_ready || _disposed || !IsVisible || Window.GetWindow(this)?.IsActive != true) return;
        _browser.Focus();
        Post(new { op = "focus" });
        _focusRequested = false;
    }

    internal void CancelFocus() => _focusRequested = false;

    internal void DisposeView()
    {
        if (_disposed) return;
        _disposed = true;
        _browser.Dispose();
    }
}
