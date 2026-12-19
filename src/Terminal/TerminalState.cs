using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace PiDesk;

internal enum TerminalKind { Session, Shell, Update, Check }

internal sealed record PendingTerminalInfo(string Key, string Cwd, TerminalKind Kind, DateTime StartedAt, bool Starting, bool Working);

internal sealed record ExternalTermInfo(
    string Tag, int Pid, string File, string? Cwd, string? SessionId, string? SessionName, DateTime? WorkingSince, long? ProcStartMs, DateTime StatusMtimeUtc);

internal enum ExternalTakeoverResult { Clear, HasIdle, HasWorking, HasLiveWindow, UnknownError, KillFailed }

internal sealed record RestartTarget(string Key, string Cwd, TerminalKind Kind, string? SessionFile, bool WasActive, bool CreatedByMcp);

internal sealed record DetachedTerminal(
    long Hwnd, string Tag, string Key, string Cwd, TerminalKind Kind, string? SessionFile, DateTime StartedAt, bool CreatedByMcp = false);

internal sealed record DetachedState(DetachedTerminal[] Terminals, string? ActiveKey);

internal sealed class TerminalWindow
{
    private const string WindowClass = "CASCADIA_HOSTING_WINDOW_CLASS";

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
            Ready = true,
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
    public string? WaitForCloseTag { get; set; }
    public bool NeedsInitialFocus { get; set; }
    public bool PreserveBackground { get; set; }
    public bool CloseSent { get; set; }
    public DateTime? CloseSentAt { get; set; }
    public bool CloseTimedOut { get; set; }
    public bool Ready { get; set; }
    public bool BrokerExited { get; set; }
    public bool Exited => BrokerExited || (Handle != IntPtr.Zero && (!Native.IsWindow(Handle)
        || (Container != IntPtr.Zero ? Native.GetParent(Handle) != Container : ReadWindowTitle(Handle) != Title)));
    public DateTime? WorkingSince { get; set; }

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
            environment["PI_HYPERLINKS"] = "1";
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
