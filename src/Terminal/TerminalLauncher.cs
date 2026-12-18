using System.IO;
using System.Text.Json;

namespace PiDesk;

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
