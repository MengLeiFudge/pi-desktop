using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PiDesk;

internal sealed record RebuildSession(string File, string Cwd, string TerminalTitle);
internal sealed record RebuildSessions(RebuildSession[] Sessions, string? ActiveFile);

internal static class DesktopRebuild
{
    private static readonly string HandoffDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "rebuild");

    private static readonly string HandoffPath = GetHandoffPath();

    public static bool IsRequested => File.Exists(HandoffPath + ".request");

    public static string? ReadFailure()
    {
        try
        {
            return File.ReadAllText(HandoffPath + ".error");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void SaveSessions(RebuildSessions state) =>
        File.WriteAllText(HandoffPath + ".json", JsonSerializer.Serialize(state));

    public static RebuildSessions? TakeSessions(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(fullPath), HandoffDir, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(fullPath), ".json", StringComparison.OrdinalIgnoreCase))
            throw new IOException("重开的会话列表路径不正确。");
        var state = JsonSerializer.Deserialize<RebuildSessions>(File.ReadAllText(fullPath));
        File.Delete(fullPath);
        return state;
    }

    public static Process Start()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (!File.Exists(Path.Combine(folder.FullName, "PiDesk.csproj"))) continue;
            var script = Path.Combine(folder.FullName, "scripts", "rebuild.ps1");
            if (!File.Exists(script)) script = Path.Combine(folder.FullName, "rebuild.ps1");
            if (!File.Exists(script)) continue;

            var info = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                WorkingDirectory = folder.FullName,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                "-CallerPid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            {
                info.ArgumentList.Add(arg);
            }
            return Process.Start(info) ?? throw new InvalidOperationException("重开脚本未启动。");
        }
        throw new FileNotFoundException("找不到 PiDesk.csproj 和 rebuild.ps1。请在源码目录运行 rebuild.cmd。");
    }

    private static string GetHandoffPath()
    {
        using var process = Process.GetCurrentProcess();
        return Path.Combine(HandoffDir, FormattableString.Invariant($"{process.Id}-{process.StartTime.ToUniversalTime().Ticks}"));
    }
}
