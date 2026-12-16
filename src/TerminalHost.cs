using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace PiDesk;

internal static class Native
{
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_CAPTION_COLOR = 35;
    public const int DWMWA_TEXT_COLOR = 36;
    public const int DWMWCP_DONOTROUND = 1;
    public const int DWMWCP_ROUND = 2;
    public const int SS_BLACKRECT = 4;
    public const int WS_CHILD = 0x40000000;
    public const int WS_VISIBLE = 0x10000000;
    public const int WS_CLIPCHILDREN = 0x02000000;
    public const int WS_CLIPSIBLINGS = 0x04000000;
    public const int WS_POPUP = unchecked((int)0x80000000);
    public const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_APPWINDOW = 0x00040000;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_HIDEWINDOW = 0x0080;
    public const uint SWP_ASYNCWINDOWPOS = 0x4000;
    public const uint GA_ROOT = 2;
    public const uint GW_OWNER = 4;
    public const uint WM_CLOSE = 0x0010;

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowEx(int exStyle, string className, string name, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? className, string title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);

    [StructLayout(LayoutKind.Sequential)]
    public struct GuiThreadInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public RECT CaretBounds;
    }

    [DllImport("user32.dll")]
    public static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    public static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    public static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetParent(IntPtr child, IntPtr parent);

    [DllImport("user32.dll")]
    public static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetCapture();

    public const int SM_CYSIZEFRAME = 33;
    public const int SM_CXPADDEDBORDER = 92;

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll")]
    public static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll")]
    public static extern IntPtr SetFocus(IntPtr hwnd);
}

internal enum TerminalKind { Session, Shell, Update, Check }

internal sealed record PendingTerminalInfo(string Key, string Cwd, TerminalKind Kind, DateTime StartedAt, bool Starting, bool Working);

internal sealed record ExternalTermInfo(
    string Tag, int Pid, string File, string? Cwd, string? SessionId, string? SessionName, DateTime? WorkingSince, long? ProcStartMs, DateTime StatusMtimeUtc);

internal enum ExternalTakeoverResult { Clear, HasIdle, HasWorking, HasLiveWindow, UnknownError, KillFailed }

internal sealed record RestartTarget(string Key, string Cwd, TerminalKind Kind, string? SessionFile, bool WasActive);

internal sealed record DetachedTerminal(
    long Hwnd, string Tag, string Key, string Cwd, TerminalKind Kind, string? SessionFile, DateTime StartedAt, bool CreatedByMcp = false);

internal sealed record DetachedState(DetachedTerminal[] Terminals, string? ActiveKey);

internal static class Shell
{
    public static string WindowsPowerShell { get; } =
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// 用户的 PowerShell：PATH 上有 PowerShell 7（pwsh）就用它，否则用系统自带的 Windows PowerShell。
    /// 「终端」用它并加载用户 profile；Pi 会话也用它，但不加载 profile（见 ResolvePiLaunch）。
    /// 找到一次后缓存；只有缓存的文件不在了（例如卸载了 PowerShell 7）才重新查找。
    public static string PowerShell =>
        _powerShell is { } cached && File.Exists(cached) ? cached : _powerShell = FindOnPath("pwsh.exe") ?? WindowsPowerShell;

    private static string? _powerShell;

    public static IReadOnlyList<string> Interactive => [PowerShell, "-NoLogo"];

    public static string AgentDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pi", "agent");

    /// 启动 Pi 会话的命令。ManagedInstallRoot 不为空时需要设置 PI_MANAGED_INSTALL_ROOT（官方 launcher 原本会设置它）。
    public sealed record PiLaunch(IReadOnlyList<string> Command, string? ManagedInstallRoot);

    /// 查找 pi 的顺序：环境变量 PI_DESK_PI_BIN → 用户 PATH → 系统 PATH → mise。
    /// PI_DESK_PI_BIN 可指定 pi 的完整路径（.ps1 / .exe / .cmd / .bat，或用 node 运行的 .js），自动查找不合适时使用。
    /// 官方安装器、npm / pnpm / bun 全局安装、nvm / volta / scoop 都把 pi 放在注册表 PATH 上；找到后用完整路径启动，
    /// 会话自身的 PATH 不变。找到的是官方安装器的 pi 时直接运行它管理的 CLI（见 ManagedCli）。
    /// mise 只在执行过 `mise activate` 的 shell 里把工具加进 PATH，前两处都没有时，
    /// 先执行 `mise env` 得到它在当前目录下的环境再运行 pi。PowerShell 不加载 profile。
    public static PiLaunch ResolvePiLaunch(IReadOnlyList<string> piArgs)
    {
        var args = string.Join(' ', piArgs.Select(Quote));
        if (PiOverride() is { } custom)
        {
            if (Path.GetExtension(custom).ToLowerInvariant() is ".js" or ".mjs" or ".cjs")
                return new([ResolveNode() ?? throw new FileNotFoundException("PI_DESK_PI_BIN 指向 JS 文件，但 PATH 上找不到 node.exe。", custom), custom, .. piArgs], null);
            if (ManagedCli(custom) is { } managedCustom && ManagedNode(custom) is { } customNode)
                return new([customNode, managedCustom.Cli, .. piArgs], managedCustom.InstallRoot);
            return new(PowerShellCommand($"& {Quote(custom)} {args}"), null);
        }
        if (Pi is { } pi)
        {
            if (ManagedCli(pi) is { } managed && ManagedNode(pi) is { } node)
                return new([node, managed.Cli, .. piArgs], managed.InstallRoot);
            return new(PowerShellCommand($"& {Quote(pi)} {args}"), null);
        }
        if (Mise is { } mise)
        {
            return new(PowerShellCommand(
                $"& {Quote(mise)} env -s pwsh | Out-String | Invoke-Expression; " +
                $"if (Get-Command pi -ErrorAction SilentlyContinue) {{ pi {args} }} else {{ " +
                "Write-Host 'PATH 和 mise 里都找不到 pi 命令。请先安装 Pi（https://pi.dev）。' -ForegroundColor Red; " +
                "Write-Host '按任意键关闭…'; [void][Console]::ReadKey($true) }"), null);
        }
        throw new FileNotFoundException("找不到 pi 命令。请先安装 Pi（https://pi.dev），并确认新开的 PowerShell 能直接运行 pi。", "pi");

        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        static IReadOnlyList<string> PowerShellCommand(string script) => [PowerShell, "-NoLogo", "-NoProfile", "-Command", script];
    }

    /// 官方安装器（https://pi.dev/install.ps1）把 pi 和 pi-launcher.js 放在 <agentDir>\bin；launcher 读取
    /// <agentDir>\install\current-version，再 spawnSync 一个 node 运行该版本的 CLI。这里按同样的规则直接找到 CLI，
    /// 每次开会话少启动一个 node。布局对不上时返回 null，按普通方式启动 pi。
    /// 与官方 pi 用同一个 node：安装时用了安装器自带的 standalone node，安装器会把它写进同目录的 pi.ps1，
    /// 该文件存在时优先用它；否则用 PATH 上的 node。
    private static string? ManagedNode(string piPath)
    {
        var standalone = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pi-node", "current", "node.exe");
        try
        {
            var shim = Path.Combine(Path.GetDirectoryName(piPath)!, "pi.ps1");
            if (File.Exists(standalone) && File.Exists(shim))
            {
                var shimText = File.ReadAllText(shim);
                if (shimText.Contains("pi-node/current/node.exe", StringComparison.OrdinalIgnoreCase)
                    || shimText.Contains(@"pi-node\current\node.exe", StringComparison.OrdinalIgnoreCase))
                    return standalone;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return ResolveNode();
    }

    private static (string Cli, string InstallRoot)? ManagedCli(string piPath)
    {
        var binDir = Path.GetDirectoryName(piPath);
        var agentDir = binDir is null ? null : Path.GetDirectoryName(binDir);
        if (agentDir is null || !File.Exists(Path.Combine(binDir!, "pi-launcher.js"))) return null;
        var installRoot = Path.Combine(agentDir, "install");
        try
        {
            // 与官方 launcher 的校验一致：版本号只允许 [0-9A-Za-z._+-]，CLI 必须位于包目录内。
            var version = File.ReadAllText(Path.Combine(installRoot, "current-version")).Trim();
            if (version is "" or "." or ".." || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '-'))
                return null;
            var packageDir = Path.GetFullPath(Path.Combine(installRoot, "releases", version, "node_modules", "@earendil-works", "pi-coding-agent"));
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(packageDir, "package.json")));
            if (!doc.RootElement.TryGetProperty("bin", out var bin)) return null;
            var relative = bin.ValueKind switch
            {
                JsonValueKind.String => bin.GetString(),
                JsonValueKind.Object when bin.TryGetProperty("pi", out var piBin) && piBin.ValueKind == JsonValueKind.String => piBin.GetString(),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(relative)) return null;
            var cli = Path.GetFullPath(Path.Combine(packageDir, relative));
            var packagePrefix = Path.TrimEndingDirectorySeparator(packageDir) + Path.DirectorySeparatorChar;
            return cli.StartsWith(packagePrefix, StringComparison.OrdinalIgnoreCase) && File.Exists(cli) ? (cli, installRoot) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// 依次读进程、用户、系统环境变量里的 PI_DESK_PI_BIN；PiDesk 打开后才设置的也能读到。设置了但文件不存在时报错。
    private static string? PiOverride()
    {
        var value = Environment.GetEnvironmentVariable("PI_DESK_PI_BIN")
                    ?? Environment.GetEnvironmentVariable("PI_DESK_PI_BIN", EnvironmentVariableTarget.User)
                    ?? Environment.GetEnvironmentVariable("PI_DESK_PI_BIN", EnvironmentVariableTarget.Machine);
        if (string.IsNullOrWhiteSpace(value)) return null;
        var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim().Trim('"')));
        return File.Exists(path) ? path : throw new FileNotFoundException($"环境变量 PI_DESK_PI_BIN 指向的文件不存在：{path}", path);
    }

    /// 同一目录下按 PowerShell 的解析优先级：先 .ps1，再按 PATHEXT 的 .exe、.cmd。
    private static string? Pi =>
        _pi is { } cached && File.Exists(cached) ? cached : _pi = FindOnPath("pi.ps1", "pi.exe", "pi.cmd");

    private static string? Mise =>
        _mise is { } cached && File.Exists(cached) ? cached : _mise = FindOnPath("mise.exe");

    private static string? _pi;
    private static string? _mise;

    public static string? ResolveNode() => FindOnPath("node.exe");

    /// 先查用户 PATH，再查系统 PATH，都直接读注册表，PiDesk 打开后才安装的工具也能找到。
    /// 同一目录下按 fileNames 的顺序取第一个存在的文件。
    public static string? FindOnPath(params string[] fileNames)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            var raw = Environment.GetEnvironmentVariable("Path", target);
            if (string.IsNullOrEmpty(raw)) continue;
            foreach (var entry in raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                // 注册表里的 PATH 可能保留 %LOCALAPPDATA% 这类未展开的变量；跳过相对路径防止当前目录劫持。
                var dir = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
                if (!Path.IsPathFullyQualified(dir) || !seen.Add(dir)) continue;
                foreach (var name in fileNames)
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        return null;
    }
}

internal sealed class TerminalWindow
{
    private const string WindowClass = "CASCADIA_HOSTING_WINDOW_CLASS";
    private Process? _launcher;

    public TerminalWindow(string key, string cwd, TerminalKind kind, string? sessionFile = null)
        : this(key, cwd, kind, sessionFile, Guid.NewGuid().ToString("N"), DateTime.Now)
    {
    }

    internal TerminalWindow(string key, string cwd, TerminalKind kind, string? sessionFile, string tag, DateTime startedAt)
    {
        Key = key;
        Cwd = cwd;
        Kind = kind;
        SessionFile = sessionFile;
        Tag = tag;
        StartedAt = startedAt;
        if (kind is TerminalKind.Update or TerminalKind.Check) WorkingSince = StartedAt;
    }

    public static TerminalWindow AttachExisting(
        string key, string cwd, TerminalKind kind, string? sessionFile, string tag, DateTime startedAt, IntPtr hwnd, bool createdByMcp = false)
    {
        return new TerminalWindow(key, cwd, kind, sessionFile, tag, startedAt)
        {
            Handle = hwnd,
            LaunchedAt = startedAt,
            CreatedByMcp = createdByMcp,
        };
    }

    public string Key { get; set; }
    public string Cwd { get; }
    public TerminalKind Kind { get; }
    public string? SessionFile { get; set; }
    public string Tag { get; }
    public DateTime StartedAt { get; }
    public bool CreatedByMcp { get; set; }
    public string Title => $"PiDesk:{Tag}";
    public IntPtr Handle { get; set; }
    public IntPtr Container { get; set; }
    public DateTime? LaunchedAt { get; private set; }
    public string? WaitForCloseTag { get; set; }
    public bool NeedsInitialFocus { get; set; }
    public bool PreserveBackground { get; set; }
    public IntPtr PreviousForeground { get; set; }
    public bool CloseSent { get; set; }
    public DateTime? CloseSentAt { get; set; }
    public bool CloseTimedOut { get; set; }
#if CONPTY_PREVIEW
    public bool Ready { get; set; }
    public bool Exited { get; set; }
#else
    public bool Ready => Handle != IntPtr.Zero;
    public bool Exited => Handle != IntPtr.Zero && (!Native.IsWindow(Handle)
        || (Container != IntPtr.Zero ? Native.GetParent(Handle) != Container : ReadWindowTitle(Handle) != Title));
#endif
    public int? LaunchExitCode => _launcher is { HasExited: true } proc ? proc.ExitCode : null;
    public DateTime? WorkingSince { get; set; }

    public void Start()
    {
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        if (!File.Exists(alias))
            throw new FileNotFoundException("找不到 Windows Terminal。请安装 Windows Terminal 并启用 wt.exe 执行别名。", alias);
        if (!Directory.Exists(Cwd))
            throw new DirectoryNotFoundException($"工作区目录不存在：{Cwd}");

        var start = new ProcessStartInfo(alias) { UseShellExecute = false, WorkingDirectory = Cwd };
        // 前台 WT 需要先完成首次显示，隐藏启动只用于后台会话。
        if (PreserveBackground) start.WindowStyle = ProcessWindowStyle.Hidden;
        start.Environment.Remove("PI_DESK_TERM");
        start.Environment.Remove("PI_DESK_WINDOW_TOKEN");
        // --focus 是 Windows Terminal 的「专注模式」（隐藏 WT 自身标签栏与标题栏），与抢前台焦点无关，后台创建也必须带上。
        var args = new List<string> { "--window", "new", "--focus", "new-tab" };
        args.AddRange(new[]
        {
            "--startingDirectory", Cwd,
            "--title", Title, "--suppressApplicationTitle", "--inheritEnvironment",
        });
        AppendCommand(args, start.Environment);
        foreach (var arg in args) start.ArgumentList.Add(arg.Replace(";", "\\;", StringComparison.Ordinal));
        _launcher = Process.Start(start) ?? throw new InvalidOperationException("Windows Terminal 未启动。");
        LaunchedAt = DateTime.Now;
        Log($"请求 Windows Terminal tag={Tag} cwd={Cwd} session={SessionFile ?? "新终端"}");
    }

    internal void AppendCommand(List<string> args, IDictionary<string, string?> environment)
    {
        if (Kind == TerminalKind.Shell)
        {
            args.AddRange(Shell.Interactive);
        }
        else if (Kind == TerminalKind.Update)
        {
            var bootstrap = Path.Combine(AppContext.BaseDirectory, "pidesk-bootstrap-update.ps1");
            var wrapper = Path.Combine(AppContext.BaseDirectory, "pidesk-update-terminal.mjs");
            if (!File.Exists(bootstrap)) throw new FileNotFoundException("缺少 PiDesk 更新引导脚本，请重新发布应用。", bootstrap);
            if (!File.Exists(wrapper)) throw new FileNotFoundException("缺少 PiDesk 更新终端脚本，请重新发布应用。", wrapper);
            environment.Remove("PI_OFFLINE");
            args.AddRange(new[]
            {
                Shell.WindowsPowerShell, "-NoLogo", "-ExecutionPolicy", "Bypass",
                "-File", bootstrap,
                "-AgentDir", Shell.AgentDir,
                "-UpdateWrapper", wrapper,
                "-StatusFile", TerminalHost.TermStatusPath(Tag),
            });
        }
        else if (Kind == TerminalKind.Check)
        {
            var checkCmd = Path.Combine(Shell.AgentDir, "scripts", "check.cmd");
            if (!File.Exists(checkCmd)) throw new FileNotFoundException($"找不到环境自检脚本：{checkCmd}", checkCmd);
            var statusFile = TerminalHost.TermStatusPath(Tag);
            var escapedCmd = checkCmd.Replace("'", "''");
            var escapedStatus = statusFile.Replace("'", "''");
            var script = $"& '{escapedCmd}'; $d = Split-Path -Parent '{escapedStatus}'; if ($d) {{ New-Item -ItemType Directory -Path $d -Force | Out-Null }}; [IO.File]::WriteAllText('{escapedStatus}', '{{\"workingSince\":null}}'); Write-Host ''; Write-Host '环境自检已结束。可继续使用 PowerShell，或从左侧关闭终端。'";
            args.AddRange([.. Shell.Interactive, "-NoExit", "-Command", script]);
        }
        else
        {
            var extension = Path.Combine(AppContext.BaseDirectory, "pidesk-terminal-status.ts");
            if (!File.Exists(extension)) throw new FileNotFoundException("缺少 PiDesk 会话状态扩展，请重新发布应用。", extension);
            environment["PI_DESK"] = "1";
            // 保留模型目录的在线刷新，只跳过 Pi 启动时的版本检查。
            environment["PI_SKIP_VERSION_CHECK"] = "1";
            environment["PI_DESK_WINDOW_TOKEN"] = Tag;
            var piArgs = new List<string> { "--extension", extension };
            if (SessionFile is not null) piArgs.AddRange(new[] { "--session", SessionFile });
            var launch = Shell.ResolvePiLaunch(piArgs);
            if (launch.ManagedInstallRoot is { } installRoot) environment["PI_MANAGED_INSTALL_ROOT"] = installRoot;
            args.AddRange(launch.Command);
        }
    }

    public IntPtr FindHandle() => FindHandle(Title);

    public static IntPtr FindHandle(string title)
    {
        var hwnd = Native.FindWindow(WindowClass, title);
        return IsWindowsTerminalWindow(hwnd) ? hwnd : IntPtr.Zero;
    }

    public static IntPtr ResolveLiveDetachedHandle(long savedHwnd, string tag)
    {
        var expectedTitle = $"PiDesk:{tag}";
        if (savedHwnd != 0)
        {
            var candidate = new IntPtr(savedHwnd);
            if (IsDetachedWtWindow(candidate, expectedTitle)) return candidate;
        }
        var found = Native.FindWindow(WindowClass, expectedTitle);
        return IsDetachedWtWindow(found, expectedTitle) ? found : IntPtr.Zero;
    }

    public static bool IsPiDeskTerminalWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && Native.IsWindow(hwnd) && IsWindowsTerminalWindow(hwnd)
        && ReadWindowTitle(hwnd).StartsWith("PiDesk:", StringComparison.Ordinal);

    private static bool IsDetachedWtWindow(IntPtr hwnd, string expectedTitle)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;
        if (Native.GetParent(hwnd) != IntPtr.Zero) return false;
        if (!IsWindowsTerminalWindow(hwnd)) return false;
        return string.Equals(ReadWindowTitle(hwnd), expectedTitle, StringComparison.Ordinal);
    }

    private static bool IsWindowsTerminalWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        try
        {
            using var owner = Process.GetProcessById((int)pid);
            return owner.ProcessName == "WindowsTerminal";
        }
        catch (Exception error) when (error is ArgumentException or Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static string ReadWindowTitle(IntPtr hwnd)
    {
        var length = Native.GetWindowTextLength(hwnd);
        if (length <= 0) return "";
        var sb = new StringBuilder(length + 1);
        var copied = Native.GetWindowText(hwnd, sb, sb.Capacity);
        return copied > 0 ? sb.ToString(0, copied) : "";
    }

    public void ReleaseLauncher()
    {
        _launcher?.Dispose();
        _launcher = null;
    }

    public static void Log(string message)
    {
        try
        {
            var dir = App.Storage;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "log.txt"), $"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(error.Message);
        }
    }
}

#if CONPTY_PREVIEW
internal sealed partial class TerminalHost : TerminalView
#else
internal sealed partial class TerminalHost : HwndHost
#endif
{
    private static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(12);
    private static readonly string TermsDir = Path.Combine(App.Runtime, "terms");
    private static readonly string StatePath = Path.Combine(App.Storage, "state.json");
    private static readonly string DetachedPath = Path.Combine(
        App.Runtime, "detached.json");

    public bool CloseAllOnExit { get; set; }
    private readonly Dictionary<string, TerminalWindow> _windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ExternalTermInfo>> _externalByFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedTermFile> _termFileCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _warnedDuplicates = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastExternalScanUtc = DateTime.MinValue;
    private readonly List<TerminalWindow> _closing = new();
#if !CONPTY_PREVIEW
    private readonly DispatcherTimer _attachTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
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
#endif
    private TerminalWindow? _active;
    private bool _hostMinimized;
    private bool _externalScanComplete;
    private string _lastStateJson = "";

    public event Action<string, string>? SessionRebound;
    public event Action<string>? Alert;
    public event Action<string, string>? StartFailed;
    public event Action<string>? BackgroundStartFailed;

#if !CONPTY_PREVIEW
    public TerminalHost()
    {
        _resizeGrips = new ResizeGrips(() => FocusActive());
        Focusable = true;
        Visibility = Visibility.Hidden;
        _attachTimer.Tick += (_, _) => AttachWindows();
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
        if (CloseAllOnExit) Shutdown(clearDetached: true);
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

    private void AttachWindows()
    {
        if (_surface == IntPtr.Zero) return;
        _closing.RemoveAll(TryCloseWindow);
        foreach (var window in _windows.Values.Where(w => w.Handle == IntPtr.Zero).ToList())
        {
            if (window.LaunchedAt is null)
            {
                if (window.PreserveBackground && !ReferenceEquals(_active, window) && IsComposing())
                {
                    if (DateTime.Now - window.StartedAt >= AttachTimeout)
                        FailStart(window, "输入法仍在组词，后台终端启动超时。请在选词后重试。");
                    continue;
                }
                if (IsClosing(window))
                {
                    if (DateTime.Now - window.StartedAt >= AttachTimeout)
                        FailStart(window, "旧终端仍在关闭。请关闭旧终端后再打开会话。");
                    continue;
                }
                try
                {
                    CaptureLaunchForeground(window);
                    window.Start();
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
                {
                    FailStart(window, error.Message);
                    continue;
                }
            }
            var hwnd = window.FindHandle();
            if (hwnd == IntPtr.Zero)
            {
                if (window.LaunchExitCode is int code && code != 0)
                    FailStart(window, $"Windows Terminal 启动失败，退出码 {code}。");
                else if (window.LaunchedAt is { } launched && DateTime.Now - launched >= AttachTimeout)
                    FailStart(window, "等待 Windows Terminal 窗口超时。请确认 WT 启用了在标题栏显示终端标题。");
                continue;
            }

            // InputSite 可能早于 WT 首次显示出现。后台启动则无需等待外框可见。
            var waitingForShow = !window.PreserveBackground && !Native.IsWindowVisible(hwnd);
            if (waitingForShow || FindInputSite(hwnd) == IntPtr.Zero)
            {
                if (DateTime.Now - window.LaunchedAt >= AttachTimeout)
                    FailStart(window, waitingForShow ? "等待 Windows Terminal 显示超时。" : "等待 Windows Terminal 输入窗口超时。请检查 Windows Terminal 版本。");
                continue;
            }

            try
            {
                var selected = ReferenceEquals(_active, window);
                var hadForeground = Native.GetForegroundWindow() == hwnd;
                window.Handle = hwnd;
                // 即使请求了隐藏，独立的 WT 仍可能在初始化结束时抢走焦点。
                // 让未选中的 WT 也立即进入隐藏容器，由宿主控制其可见性。
                EmbedHandle(window, hwnd);
                window.ReleaseLauncher();
                if (hadForeground)
                {
                    // 兼容忽略隐藏请求的 WT，用户已经切到别处时保留新的前台窗口。
                    var fg = Native.GetForegroundWindow();
                    if ((fg == IntPtr.Zero || fg == hwnd) && Native.IsWindow(window.PreviousForeground))
                        Native.SetForegroundWindow(window.PreviousForeground);
                }
                if (selected) ShowActive(renewFocus: true);
                TerminalWindow.Log($"接管 Windows Terminal tag={window.Tag} hwnd=0x{hwnd:X} selected={selected}");
            }
            catch (Win32Exception error)
            {
                FailStart(window, $"嵌入 Windows Terminal 失败（{error.NativeErrorCode}）：{error.Message}");
            }
        }
        if (_closing.All(w => w.CloseTimedOut) && _windows.Values.All(w => w.Handle != IntPtr.Zero))
            _attachTimer.Stop();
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

    private void FailStart(TerminalWindow window, string message)
    {
        TerminalWindow.Log($"终端启动失败 tag={window.Tag}：{message}");
        var background = window.PreserveBackground && !ReferenceEquals(_active, window);
        CloseKey(window.Key);
        if (background) BackgroundStartFailed?.Invoke(message);
        else Dispatcher.BeginInvoke(() => StartFailed?.Invoke(window.Key, message));
    }

    /// immediate=false 时节流 WT 的尺寸同步：首次立即生效，连续变化期间推迟到停顿 TerminalResizeQuiet 后。
    /// 嵌入后 PiDesk 与 WT 的输入队列相连，SWP_ASYNCWINDOWPOS 不再异步，每次改尺寸 UI 线程都要等 WT
    /// 完成布局（实测约 40 ms），WT 还会把新尺寸传给 ConPTY 让 Pi 整屏重排。拖动缩放时逐像素同步会严重卡顿。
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

#endif
    public string OpenSession(string? sessionFile, string cwd, bool activate = true, string? waitForCloseTag = null, bool createdByMcp = false)
    {
        var key = sessionFile ?? $"new:{Guid.NewGuid():N}";
        if (_windows.TryGetValue(key, out var existing))
        {
            if (!existing.Exited)
            {
                if (activate && !ActivateKey(key)) return "";
                return key;
            }
            CloseKey(key);
        }
        return OpenWindow(new TerminalWindow(key, cwd, TerminalKind.Session, sessionFile) { WaitForCloseTag = waitForCloseTag, CreatedByMcp = createdByMcp }, activate);
    }

    public string OpenShell(string cwd, bool activate = true, string? waitForCloseTag = null) =>
        OpenWindow(new TerminalWindow($"shell:{Guid.NewGuid():N}", cwd, TerminalKind.Shell) { WaitForCloseTag = waitForCloseTag }, activate);

    public string OpenUpdate(string cwd)
    {
        SyncWindows();
        var running = _windows.Values.FirstOrDefault(w => w.Kind == TerminalKind.Update && w.WorkingSince is not null);
        if (running is not null && ActivateKey(running.Key)) return running.Key;
        return OpenWindow(new TerminalWindow($"update:{Guid.NewGuid():N}", cwd, TerminalKind.Update));
    }

    public string OpenCheck(string cwd)
    {
        SyncWindows();
        var running = _windows.Values.FirstOrDefault(w => w.Kind == TerminalKind.Check && w.WorkingSince is not null);
        if (running is not null && ActivateKey(running.Key)) return running.Key;
        return OpenWindow(new TerminalWindow($"check:{Guid.NewGuid():N}", cwd, TerminalKind.Check));
    }

    public bool CanRestart(string key) => _windows.TryGetValue(key, out var window) && window.Kind is not (TerminalKind.Update or TerminalKind.Check);

    private bool IsClosing(TerminalWindow window) =>
        (window.WaitForCloseTag is not null && _closing.Any(w =>
            !w.Exited && string.Equals(w.Tag, window.WaitForCloseTag, StringComparison.OrdinalIgnoreCase)))
        || (window.SessionFile is not null && _closing.Any(w =>
            !w.Exited && string.Equals(w.SessionFile, window.SessionFile, StringComparison.OrdinalIgnoreCase)));

#if !CONPTY_PREVIEW
    private static bool IsComposing()
    {
        // 同一 WT 线程上的新窗口会结束搜狗拼音的组词。只检查组词窗口是否可见。
        var candidate = IntPtr.Zero;
        while ((candidate = Native.FindWindowEx(IntPtr.Zero, candidate, "SoPY_Comp", null)) != IntPtr.Zero)
            if (Native.IsWindowVisible(candidate)) return true;
        return false;
    }

    private void CaptureLaunchForeground(TerminalWindow window)
    {
        var fg = Native.GetForegroundWindow();
        window.PreviousForeground = TerminalWindow.IsPiDeskTerminalWindow(fg)
            ? _windows.Values.FirstOrDefault(w => w.Handle == IntPtr.Zero && w.FindHandle() == fg)?.PreviousForeground ?? IntPtr.Zero
            : fg;
    }

    private string OpenWindow(TerminalWindow window, bool activate = true)
    {
        window.PreserveBackground = !activate;
        try
        {
            if (!IsClosing(window) && (activate || !IsComposing()))
            {
                CaptureLaunchForeground(window);
                window.Start();
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
        {
            window.ReleaseLauncher();
            TerminalWindow.Log($"启动终端失败：{error.Message}");
            if (activate) StartFailed?.Invoke(window.Key, error.Message);
            else BackgroundStartFailed?.Invoke(error.Message);
            return "";
        }
        _windows.Add(window.Key, window);
        if (activate) ActivateKey(window.Key);
        _attachTimer.Start();
        PublishState();
        return window.Key;
    }

    public bool ActivateKey(string key)
    {
        if (!_windows.TryGetValue(key, out var window) || window.Exited) return false;
        if (!ReferenceEquals(_active, window))
        {
            var previous = _active;
            SuspendFocusRecovery();
            _active = window;
            window.NeedsInitialFocus = true;
            ShowActive(renewFocus: true);
            if (previous is not null)
            {
                HideContainer(previous);
            }
            PublishState();
            return true;
        }
        ShowActive();
        PublishState();
        return true;
    }

    public void SetHostMinimized(bool minimized)
    {
        if (_hostMinimized == minimized) return;
        _hostMinimized = minimized;
        PublishState();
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

    public void CloseKey(string key)
    {
        if (!_windows.Remove(key, out var window)) return;
        if (ReferenceEquals(_active, window)) HideActive();
        if (!TryCloseWindow(window))
        {
            _closing.Add(window);
            _attachTimer.Start();
        }
        PublishState();
    }

    private static bool TryCloseWindow(TerminalWindow window)
    {
        if (window.LaunchedAt is not { } launched) return true;
        if (window.Handle == IntPtr.Zero) window.Handle = window.FindHandle();
        var hwnd = window.Handle;
        if (hwnd == IntPtr.Zero && (window.LaunchExitCode is null or 0) && DateTime.Now - launched < AttachTimeout)
            return false;
        window.ReleaseLauncher();
        if (hwnd == IntPtr.Zero || window.Exited)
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

#endif
    public string? RestartKey(string key, bool activate = true)
    {
        if (!_windows.TryGetValue(key, out var window) || window.Kind is TerminalKind.Update or TerminalKind.Check) return null;
        var show = activate || ReferenceEquals(_active, window);
        var oldTag = window.Tag;
        CloseKey(key);
        var next = window.Kind == TerminalKind.Shell
            ? OpenShell(window.Cwd, show, waitForCloseTag: oldTag)
            : OpenSession(window.SessionFile, window.Cwd, show, waitForCloseTag: oldTag, createdByMcp: window.CreatedByMcp);
        return next.Length == 0 ? null : next;
    }

    public List<RestartTarget> CaptureRestartTargets() =>
        _windows.Values
            .Where(w => !w.Exited && CanRestart(w.Key))
            .OrderBy(w => ReferenceEquals(_active, w) ? 1 : 0)
            .ThenBy(w => w.StartedAt)
            .Select(w => new RestartTarget(w.Key, w.Cwd, w.Kind, w.SessionFile, ReferenceEquals(_active, w)))
            .ToList();

    public bool FlushClosing()
    {
        _closing.RemoveAll(TryCloseWindow);
        return _closing.Count == 0;
    }

    public bool SyncWindows(IReadOnlySet<string>? visibleSessions = null, bool forceExternalScan = true)
    {
        _closing.RemoveAll(TryCloseWindow);
        foreach (var window in _windows.Values.ToList())
        {
            if (window.Exited)
            {
                CloseKey(window.Key);
                continue;
            }
            if (window.Kind == TerminalKind.Shell || ReadTermStatus(window.Tag) is not { } status) continue;
            window.WorkingSince = status.WorkingSince;
            if (window.Kind != TerminalKind.Session || status.File is not { } file || !File.Exists(file)) continue;
            window.SessionFile = file;
            if (window.CreatedByMcp) Sessions.MarkCreatedByMcp(file);
            if (visibleSessions?.Contains(file) != true || string.Equals(window.Key, file, StringComparison.OrdinalIgnoreCase) || _windows.ContainsKey(file)) continue;

            var oldKey = window.Key;
            _windows.Remove(oldKey);
            window.Key = file;
            _windows.Add(file, window);
            SessionRebound?.Invoke(oldKey, file);
            TerminalWindow.Log($"标签绑定 tag={window.Tag} session={file}");
        }
        var complete = ScanExternalTerms(force: forceExternalScan);
        CheckDuplicates();
        PublishState();
        return complete;
    }

    private sealed record TermStatus(string? File, string? Cwd, string? SessionId, string? SessionName, DateTime? WorkingSince, int? Pid, long? ProcStartMs, bool Alive);

    private sealed record CachedTermFile(long Length, DateTime LastWriteTimeUtc, TermStatus? Status, bool KnownDead);

    internal static string TermStatusPath(string tag) => Path.Combine(TermsDir, tag + ".wt.json");

    private TermStatus? ReadTermStatus(string tag)
    {
        var path = TermStatusPath(tag);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (_termFileCache.TryGetValue(path, out var cached) && cached.Length == info.Length && cached.LastWriteTimeUtc == info.LastWriteTimeUtc)
                return cached.Status;
            var status = ReadTermStatusFile(path);
            if (status is not null) _termFileCache[path] = new CachedTermFile(info.Length, info.LastWriteTimeUtc, status, !status.Alive);
            return status;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static TermStatus? ReadTermStatusFile(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var file = root.TryGetProperty("file", out var fileValue) && fileValue.ValueKind == JsonValueKind.String
                && fileValue.GetString() is { Length: > 0 } filePath ? Path.GetFullPath(filePath) : null;
            var cwd = root.TryGetProperty("cwd", out var cwdValue) && cwdValue.ValueKind == JsonValueKind.String
                && cwdValue.GetString() is { Length: > 0 } cwdPath ? cwdPath : null;
            var sessionId = root.TryGetProperty("sessionId", out var idValue) && idValue.ValueKind == JsonValueKind.String
                && idValue.GetString() is { Length: > 0 } sid ? sid : null;
            var sessionName = root.TryGetProperty("sessionName", out var nameValue) && nameValue.ValueKind == JsonValueKind.String
                && nameValue.GetString() is { Length: > 0 } sname ? sname : null;
            var workingSince = root.TryGetProperty("workingSince", out var started) && started.ValueKind == JsonValueKind.String
                && started.TryGetDateTimeOffset(out var time) ? (DateTime?)time.LocalDateTime : null;
            var pid = root.TryGetProperty("pid", out var pidValue) && pidValue.ValueKind == JsonValueKind.Number
                && pidValue.TryGetInt32(out var parsedPid) && parsedPid > 0 ? parsedPid : (int?)null;
            var procStartMs = root.TryGetProperty("procStartMs", out var startValue) && startValue.ValueKind == JsonValueKind.Number
                && startValue.TryGetInt64(out var parsedStart) && parsedStart > 0 ? parsedStart : (long?)null;
            var alive = !root.TryGetProperty("alive", out var aliveValue) || aliveValue.ValueKind != JsonValueKind.False;
            return new TermStatus(file, cwd, sessionId, sessionName, workingSince, pid, procStartMs, alive);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsVerifiedPiNodeProcess(int pid, long? procStartMs, DateTime statusMtimeUtc)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited || !string.Equals(proc.ProcessName, "node", StringComparison.OrdinalIgnoreCase))
                return false;
            var actualStartUtc = proc.StartTime.ToUniversalTime();
            if (procStartMs is { } expectedMs)
            {
                var expectedUtc = DateTimeOffset.FromUnixTimeMilliseconds(expectedMs).UtcDateTime;
                return Math.Abs((actualStartUtc - expectedUtc).TotalSeconds) <= 5;
            }
            // 兼容旧版状态文件（无 procStartMs）：进程启动时间必须不晚于状态文件写入时间，防止 PID 复用误认。
            return actualStartUtc <= statusMtimeUtc;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static HashSet<string> ReadOtherLiveHostTags()
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var otherState = Path.Combine(App.Runtime, "state.json");
            if (!File.Exists(otherState)) return tags;
            using var doc = JsonDocument.Parse(File.ReadAllText(otherState));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return tags;
            if (!root.TryGetProperty("pid", out var pidEl) || pidEl.ValueKind != JsonValueKind.Number || !pidEl.TryGetInt32(out var hostPid))
                return tags;
            if (hostPid <= 0 || hostPid == Environment.ProcessId) return tags;
            if (root.TryGetProperty("alive", out var aliveEl) && aliveEl.ValueKind == JsonValueKind.False)
                return tags;
            using var proc = Process.GetProcessById(hostPid);
            if (proc.HasExited || !string.Equals(proc.ProcessName, "PiDesk", StringComparison.OrdinalIgnoreCase))
                return tags;
            if (root.TryGetProperty("terminals", out var terms) && terms.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in terms.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("tag", out var tEl)
                        && tEl.ValueKind == JsonValueKind.String
                        && tEl.GetString() is { Length: > 0 } t)
                    {
                        tags.Add(t);
                    }
                }
            }
        }
        catch
        {
        }
        return tags;
    }

    private bool ScanExternalTerms(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastExternalScanUtc < TimeSpan.FromSeconds(4)) return _externalScanComplete;
        var tracked = _windows.Values.Concat(_closing).Select(w => w.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var next = new Dictionary<string, List<ExternalTermInfo>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var info in new DirectoryInfo(TermsDir).EnumerateFiles("*.wt.json"))
            {
                var tag = info.Name[..^".wt.json".Length];
                var path = info.FullName;
                seen.Add(path);
                if (!Guid.TryParseExact(tag, "N", out _) || tracked.Contains(tag)) continue;
                if (!_termFileCache.TryGetValue(path, out var cached) || cached.Length != info.Length || cached.LastWriteTimeUtc != info.LastWriteTimeUtc)
                {
                    var status = ReadTermStatusFile(path);
                    if (status is null) return _externalScanComplete = false;
                    cached = new CachedTermFile(info.Length, info.LastWriteTimeUtc, status, !status.Alive || status.Pid is null || status.File is null);
                    _termFileCache[path] = cached;
                }
                if (cached.KnownDead || cached.Status is not { Pid: int pid, File: string file } live) continue;
                if (!IsVerifiedPiNodeProcess(pid, live.ProcStartMs, info.LastWriteTimeUtc))
                {
                    _termFileCache[path] = cached with { KnownDead = true };
                    continue;
                }
                if (!next.TryGetValue(file, out var group)) next[file] = group = new();
                group.Add(new ExternalTermInfo(tag, pid, file, live.Cwd, live.SessionId, live.SessionName, live.WorkingSince, live.ProcStartMs, info.LastWriteTimeUtc));
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            TerminalWindow.Log($"读取终端状态失败：{error.Message}");
            return _externalScanComplete = false;
        }
        _externalByFile.Clear();
        foreach (var pair in next) _externalByFile.Add(pair.Key, pair.Value);
        foreach (var path in _termFileCache.Keys.Where(p => !seen.Contains(p)).ToArray()) _termFileCache.Remove(path);
        _lastExternalScanUtc = now;
        _externalScanComplete = true;
        return true;
    }

    private void CheckDuplicates()
    {
        var trackedByFile = _windows.Values
            .Where(w => !w.Exited && w.SessionFile is not null)
            .GroupBy(w => w.SessionFile!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var activeDupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (file, group) in trackedByFile)
        {
            _externalByFile.TryGetValue(file, out var externals);
            var extCount = externals?.Count ?? 0;
            if (group.Count <= 1 && extCount == 0) continue;

            activeDupKeys.Add(file);
            if (!_warnedDuplicates.Add(file)) continue;

            var tags = string.Join(",", group.Select(w => w.Tag));
            if (extCount > 0)
            {
                var extDesc = string.Join(", ", externals!.Select(e => $"{e.Tag[..8]}(PID {e.Pid}{(e.WorkingSince is not null ? "·工作中" : "·空闲")})"));
                TerminalWindow.Log($"重复会话：{file} 上挂着内嵌终端 tag={tags}，同时后台存在未托管 Pi 进程 {extDesc}");
            }
            else
            {
                TerminalWindow.Log($"重复会话：{file} 上挂着 {group.Count} 个终端 tag={tags}");
                Alert?.Invoke("同一个会话开了多个终端（" + Path.GetFileNameWithoutExtension(file) + "）。先关掉多余的终端再继续。");
            }
        }

        _warnedDuplicates.IntersectWith(activeDupKeys);
    }

    public List<PendingTerminalInfo> PendingTerminals() =>
        _windows.Values
            .Where(w => !w.Exited && !string.Equals(w.Key, w.SessionFile, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(w => w.StartedAt)
            .Select(w => new PendingTerminalInfo(w.Key, w.Cwd, w.Kind, w.StartedAt, !w.Ready, w.WorkingSince is not null))
            .ToList();

    public bool IsOpen(string? key) =>
        key is not null && _windows.TryGetValue(key, out var window) && !window.Exited && window.Ready;

    public bool IsStarting(string? key) =>
        key is not null && _windows.TryGetValue(key, out var window) && !window.Exited && !window.Ready;

    public bool IsWorking(string? key) => WorkingSince(key) is not null;

    public DateTime? WorkingSince(string? key)
    {
        if (key is null) return null;
        DateTime? earliest = _windows.TryGetValue(key, out var window) && !window.Exited
            ? window.WorkingSince
            : null;
        if (_externalByFile.TryGetValue(key, out var externals))
        {
            foreach (var ext in externals)
            {
                if (ext.WorkingSince is { } extSince && (earliest is null || extSince < earliest.Value))
                    earliest = extSince;
            }
        }
        return earliest;
    }

    public IReadOnlyList<ExternalTermInfo> ExternalTermsFor(string? sessionFile) =>
        sessionFile is not null && _externalByFile.TryGetValue(sessionFile, out var list)
            ? list
            : Array.Empty<ExternalTermInfo>();

    public IReadOnlyList<ExternalTermInfo> AllExternalTerms() =>
        _externalByFile.Values.SelectMany(list => list).ToList();

    public bool HasExternalLive(string? sessionFile) =>
        sessionFile is not null && _externalByFile.TryGetValue(sessionFile, out var list) && list.Count > 0;

    public IEnumerable<string> ExternalSignatureParts() =>
        _externalByFile
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair =>
            {
                var summary = string.Join(",", pair.Value.OrderBy(e => e.Tag, StringComparer.OrdinalIgnoreCase)
                    .Select(e => $"{e.Tag}:{e.Pid}:{e.WorkingSince?.Ticks ?? 0}:{e.SessionName ?? ""}"));
                return $"ext:{pair.Key}:{summary}";
            });

    private static bool RequestExternalShutdown(ExternalTermInfo ext, bool onlyIfIdle)
    {
        var temp = "";
        var request = "";
        try
        {
            using var process = Process.GetProcessById(ext.Pid);
            _ = process.SafeHandle;
            var inbox = Path.Combine(Path.GetDirectoryName(TermsDir)!, "inbox", ext.Tag);
            request = Path.Combine(inbox, $"{Guid.NewGuid():N}.json");
            temp = request + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new { action = "shutdown", pid = ext.Pid, file = ext.File, procStartMs = ext.ProcStartMs, onlyIfIdle, expires = DateTimeOffset.UtcNow.AddMilliseconds(1500).ToUnixTimeMilliseconds() }));
            File.Move(temp, request);
            return process.WaitForExit(1500);
        }
        catch (ArgumentException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            if (temp.Length > 0) DeleteFileQuiet(temp);
            if (request.Length > 0) DeleteFileQuiet(request);
        }
    }

    public bool HasExternalWorking(string? sessionFile) =>
        sessionFile is not null
        && _externalByFile.TryGetValue(sessionFile, out var list)
        && list.Any(e => e.WorkingSince is not null);

    /// 先列出当前占用者，收到用户确认后只通知对话框中展示的终端退出。
    public ExternalTakeoverResult RevalidateExternalsBeforeOpen(string sessionFile, IReadOnlyList<ExternalTermInfo>? confirmed = null)
    {
        if (!ScanExternalTerms(force: true)) return ExternalTakeoverResult.UnknownError;
        if (!_externalByFile.TryGetValue(sessionFile, out var list)) return ExternalTakeoverResult.Clear;
        if (File.Exists(DetachedPath)) return ExternalTakeoverResult.HasLiveWindow;
        var owned = ReadOtherLiveHostTags();
        if (list.Any(e => owned.Contains(e.Tag) || TerminalWindow.FindHandle($"PiDesk:{e.Tag}") != IntPtr.Zero))
            return ExternalTakeoverResult.HasLiveWindow;
        if (confirmed is null) return list.Any(e => e.WorkingSince is not null) ? ExternalTakeoverResult.HasWorking : ExternalTakeoverResult.HasIdle;
        if (list.Any(current => !confirmed.Any(shown => shown.Tag == current.Tag && shown.Pid == current.Pid
            && shown.ProcStartMs == current.ProcStartMs && shown.WorkingSince == current.WorkingSince)))
            return ExternalTakeoverResult.UnknownError;
        if (list.Any(e => !RequestExternalShutdown(e, onlyIfIdle: e.WorkingSince is null))) return ExternalTakeoverResult.KillFailed;
        if (!ScanExternalTerms(force: true) || _externalByFile.ContainsKey(sessionFile)) return ExternalTakeoverResult.UnknownError;
        return ExternalTakeoverResult.Clear;
    }

    public HashSet<string> OpenSessionFiles() =>
        _windows.Values.Concat(_closing).Where(w => w.SessionFile is not null && !w.Exited)
            .Select(w => w.SessionFile!)
            .Concat(_externalByFile.Keys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public RebuildSession[] CaptureRebuildSessions() =>
        _windows.Values.Where(window => !window.Exited && File.Exists(window.SessionFile))
            .Select(window => new RebuildSession(window.SessionFile!, window.Cwd, window.Title)).ToArray();

    public IEnumerable<string> OpenKeys() => _windows.Keys;

    public string? GetTag(string key) =>
        _windows.TryGetValue(key, out var window) && !window.Exited ? window.Tag : null;

    public string? FindKeyByTarget(string? tag, string? key, string? sessionFile)
    {
        // 请求携带 tag 时严格按该终端实例匹配，绝不回退到同文件的新终端实例，避免误关/误聚焦重启后的新终端。
        if (!string.IsNullOrWhiteSpace(tag))
        {
            var trimmedTag = tag.Trim();
            var exactTag = _windows.Values.FirstOrDefault(w => !w.Exited && string.Equals(w.Tag, trimmedTag, StringComparison.OrdinalIgnoreCase));
            TerminalWindow? matched = exactTag;
            if (matched is null)
            {
                var prefixMatches = _windows.Values.Where(w => !w.Exited && w.Tag.StartsWith(trimmedTag, StringComparison.OrdinalIgnoreCase)).ToList();
                if (prefixMatches.Count == 1) matched = prefixMatches[0];
            }
            if (matched is null) return null;
            if (!string.IsNullOrWhiteSpace(sessionFile)
                && matched.SessionFile is not null
                && !string.Equals(matched.SessionFile, sessionFile, StringComparison.OrdinalIgnoreCase))
                return null;
            return matched.Key;
        }

        if (!string.IsNullOrWhiteSpace(key) && _windows.TryGetValue(key, out var byKey) && !byKey.Exited)
            return byKey.Key;

        if (!string.IsNullOrWhiteSpace(sessionFile))
        {
            var byFile = _windows.Values.FirstOrDefault(w => !w.Exited && string.Equals(w.SessionFile, sessionFile, StringComparison.OrdinalIgnoreCase));
            if (byFile is not null) return byFile.Key;
        }

        return null;
    }

    public bool IsCreatedByMcp(string key) =>
        _windows.TryGetValue(key, out var window) && !window.Exited && window.CreatedByMcp;

    public bool TryGetWindowInfo(string key, out string tag, out string cwd, out string? sessionFile, out bool starting, out bool open, out bool active)
    {
        if (_windows.TryGetValue(key, out var window) && !window.Exited)
        {
            tag = window.Tag;
            cwd = window.Cwd;
            sessionFile = window.SessionFile;
            starting = !window.Ready;
            open = window.Ready;
            active = ReferenceEquals(_active, window);
            return true;
        }
        tag = "";
        cwd = "";
        sessionFile = null;
        starting = false;
        open = false;
        active = false;
        return false;
    }

#if !CONPTY_PREVIEW
    public (bool Success, string? Error, RebuildSession[] Fallback) DetachAll(string? activeKey)
    {
        if (_windows.Count == 0 && _closing.Count == 0)
            return (true, null, Array.Empty<RebuildSession>());

        if (!FlushClosing() || _windows.Values.Any(w => w.Handle == IntPtr.Zero && !w.Exited))
            return (false, "终端正在启动或关闭，请稍后再试。", Array.Empty<RebuildSession>());
        var existing = ReadDetachedForMerge();
        if (existing is null) return (false, "无法读取后台终端清单，请稍后再试。", Array.Empty<RebuildSession>());
        _attachTimer.Stop();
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
            if (window.Handle == IntPtr.Zero) window.Handle = window.FindHandle();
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
                window.ReleaseLauncher();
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
                        w.ReleaseLauncher();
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
            w.ReleaseLauncher();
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

    public (int Count, string? ActiveKey) ReattachDetached()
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

#endif
    private static void DeleteFileQuiet(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TerminalWindow.Log($"清理状态文件失败 {path}：{error.Message}");
        }
    }

#if !CONPTY_PREVIEW
    public void Shutdown(bool clearDetached = false)
    {
        _attachTimer.Stop();
        HideActive();
        foreach (var window in _windows.Values.Concat(_closing))
        {
            if (!TryCloseWindow(window)) window.ReleaseLauncher();
        }
        _windows.Clear();
        _closing.Clear();
        if (clearDetached) DeleteFileQuiet(DetachedPath);
        PublishState(alive: false);
    }

#endif
    private void PublishState(bool alive = true)
    {
        try
        {
            var terminals = _windows.Values
                .Where(w => !w.Exited)
                .OrderBy(w => w.StartedAt)
                .Select(w => new
                {
                    tag = w.Tag,
                    key = w.Key,
                    kind = w.Kind.ToString(),
                    cwd = w.Cwd,
                    sessionFile = w.SessionFile,
                    startedAt = w.StartedAt,
                    starting = !w.Ready,
                    open = w.Ready,
                    workingSince = w.WorkingSince,
                    active = !_hostMinimized && ReferenceEquals(_active, w),
                    createdByMcp = w.CreatedByMcp,
                })
                .ToArray();

            var payload = new
            {
                pid = Environment.ProcessId,
                alive,
                hostMinimized = _hostMinimized,
                activeKey = _active?.Key,
                terminals,
            };
            var json = JsonSerializer.Serialize(payload);
            if (alive && string.Equals(json, _lastStateJson, StringComparison.Ordinal)) return;

            var dir = Path.GetDirectoryName(StatePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = $"{StatePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, StatePath, overwrite: true);
            _lastStateJson = json;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 保留上一次写成功的快照，让下一次发布能重试写入。
        }
    }
}
