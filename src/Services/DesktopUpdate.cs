using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiDesk;

internal sealed record DesktopUpdate(string Current, string Tag, string Notes, bool Available, string? Digest, long Size)
{
    private const string Repository = "MengLeiFudge/pi-desktop";
    internal const string GitHub = "https://github.com/" + Repository;
    private static readonly HttpClient Client = new() { DefaultRequestHeaders = { { "User-Agent", "PiDesk-Updater" } } };
    private static readonly DirectoryInfo InstallDir = new(AppContext.BaseDirectory);
    internal static string? SourceRoot { get; } = InstallDir.Name.Equals("out", StringComparison.OrdinalIgnoreCase)
        && !File.Exists(Path.Combine(InstallDir.FullName, "pidesk-files.txt"))
        && InstallDir.Parent is { } source && File.Exists(Path.Combine(source.FullName, "PiDesk.csproj"))
        && File.Exists(Path.Combine(source.FullName, "scripts", "rebuild.ps1")) ? source.FullName : null;

    internal static string BuildLabel
    {
        get
        {
            var assembly = typeof(DesktopUpdate).Assembly;
            if (SourceRoot == null) return $"发布版  v{assembly.GetName().Version!.ToString(3)}";
            return Revision == "HEAD" ? "源码版" : $"源码版  {Revision[..7]}";
        }
    }

    private static string Revision
    {
        get
        {
            var revision = typeof(DesktopUpdate).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+').Last();
            return revision != null && Regex.IsMatch(revision, "^[a-f0-9]{40}$") ? revision : "HEAD";
        }
    }

    internal static async Task<DesktopUpdate> CheckAsync(CancellationToken token)
    {
        using var response = await GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", token);
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        var release = json.RootElement;
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        if (!Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") || !Version.TryParse(tag[1..], out var latest))
            throw new InvalidDataException("GitHub 发布版本号无法识别。");
        var notes = release.GetProperty("body").GetString();
        if (string.IsNullOrWhiteSpace(notes)) notes = "此版本未提供更新说明。";
        if (SourceRoot != null)
        {
            var commit = Revision;
            var current = await GitAsync(token, "describe", "--tags", "--always", "--match", "v[0-9]*", commit);
            var merged = await GitAsync(token, "tag", "--merged", commit, "--list", tag);
            return new(current, tag, notes, merged != tag, null, 0);
        }

        var version = typeof(DesktopUpdate).Assembly.GetName().Version!.ToString(3);
        var available = latest > Version.Parse(version);
        var asset = release.GetProperty("assets").EnumerateArray().FirstOrDefault(a =>
            a.GetProperty("name").GetString() == $"PiDesk-{tag}-win-x64.zip");
        if (available && asset.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException($"{tag} 暂无 Windows x64 安装包。");
        if (!available) return new("v" + version, tag, notes, false, null, 0);
        var digest = asset.TryGetProperty("digest", out var hash) ? hash.GetString() : null;
        if (digest == null || !Regex.IsMatch(digest, @"\Asha256:[a-fA-F0-9]{64}\z"))
            throw new InvalidDataException("GitHub 未提供有效的 SHA-256，已停止更新。");
        return new("v" + version, tag, notes, true, digest[7..], asset.GetProperty("size").GetInt64());
    }

    internal async Task<string> PrepareAsync(IProgress<(string Text, double? Percent)> progress, CancellationToken token)
    {
        // 暂存和安装目录必须同卷。源码版放在 obj 内，避免 Git 把更新产物当成本地改动。
        if (SourceRoot == null) CheckInstallDirectory();
        var parent = SourceRoot == null ? InstallDir.Parent!.FullName : Path.Combine(SourceRoot, "obj");
        var stage = Path.Combine(parent, $".pidesk-update-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            string? target = null;
            string? originalHead = null;
            if (SourceRoot != null)
            {
                progress.Report(("正在拉取稳定版源码…", null));
                await CheckBranchAsync(token);
                var reference = "refs/tags/" + Tag;
                await GitAsync(token, "fetch", "--no-tags", GitHub + ".git", $"{reference}:{reference}");
                await CheckBranchAsync(token);
                target = await GitAsync(token, "rev-parse", reference + "^{commit}");
                originalHead = await GitAsync(token, "rev-parse", "HEAD");
                if (await GitAsync(token, "merge-base", originalHead, target) != originalHead)
                    throw new InvalidOperationException("本地分支含有额外提交，已停止更新。请在 Git 中检查分支后手动编译。");
                progress.Report(("正在编译稳定版，完成后将快进 main 并重开面板…", null));
                // 先编译确认的提交。依赖安装或构建失败时，本地源码仍停在原提交。
                var archive = Path.Combine(stage, "source.zip");
                var source = Path.Combine(stage, "source");
                await GitAsync(token, "archive", "--format=zip", "-o", archive, target);
                await Task.Run(() => ZipFile.ExtractToDirectory(archive, source), token);
                File.Delete(archive);
                await RunAsync(source, "dotnet.exe", token, "publish", "PiDesk.csproj", "-c", "Release", "--nologo", "-o",
                    Path.Combine(stage, "PiDesk"), $"-p:Version={Tag[1..]}", $"-p:SourceRevisionId={target}");
                await Task.Run(() => Directory.Delete(source, true), token);
            }
            else
            {
                await DownloadAsync(stage, progress, token);
            }
            ValidatePackage(Path.Combine(stage, "PiDesk"));
            using var script = typeof(DesktopUpdate).Assembly.GetManifestResourceStream("PiDesk.install-update.ps1")!;
            using var file = File.Create(Path.Combine(stage, "install-update.ps1"));
            await script.CopyToAsync(file, token);
            if (target != null)
            {
                await CheckBranchAsync(token);
                if (await GitAsync(token, "rev-parse", "HEAD") != originalHead)
                    throw new InvalidOperationException("编译期间 main 已改变，请重新检查更新。");
                await GitAsync(token, "merge", "--ff-only", target);
            }
            return stage;
        }
        catch
        {
            try { Directory.Delete(stage, true); }
            catch (Exception error) { TerminalWindow.Log($"清理更新暂存目录失败。{error.Message}"); }
            throw;
        }
    }

    private static void CheckInstallDirectory()
    {
        var manifest = Path.Combine(InstallDir.FullName, "pidesk-files.txt");
        if (!File.Exists(manifest) || InstallDir.Parent == null || InstallDir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("请将官方发布包完整解压到独立文件夹，再从该目录检查更新。");
        var files = File.ReadAllLines(manifest).ToHashSet(StringComparer.OrdinalIgnoreCase);
        files.Add("pidesk-files.txt");
        foreach (var item in InstallDir.EnumerateFileSystemInfos())
            if (!files.Contains(item.Name)) throw new IOException($"安装目录还包含 {item.Name}。请先将它移出，避免更新时一同移动。");
    }

    private static async Task<HttpResponseMessage> GetAsync(string url, CancellationToken token)
    {
        try { return await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token); }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            await Task.Delay(500, token);
            return await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        }
    }

    private async Task DownloadAsync(string stage, IProgress<(string Text, double? Percent)> progress, CancellationToken token)
    {
        var zip = Path.Combine(stage, "update.zip");
        using var response = await GetAsync($"{GitHub}/releases/download/{Tag}/PiDesk-{Tag}-win-x64.zip", token);
        response.EnsureSuccessStatusCode();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var stream = await response.Content.ReadAsStreamAsync(token))
        await using (var output = File.Create(zip))
        {
            var buffer = new byte[131072];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, token)) > 0)
            {
                total += read;
                if (total > Size) throw new InvalidDataException("安装包超过预期大小。");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), token);
                progress.Report(("正在下载更新…", total * 100.0 / Size));
            }
            if (total != Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装包 SHA-256 校验失败，已停止更新。");
        }
        progress.Report(("校验通过，正在解压…", null));
        await Task.Run(() => ZipFile.ExtractToDirectory(zip, stage), token);
        File.Delete(zip);
    }

    private void ValidatePackage(string directory)
    {
        foreach (var name in new[] { "PiDesk.exe", "PiDesk.dll", "PiDesk.runtimeconfig.json", "PiDesk.deps.json", "broker.sha256",
            "terminal/broker.mjs", "web/terminal.html", "pidesk-core.mjs", "pidesk-mcp.mjs", "pidesk-ctl.mjs" })
            if (!File.Exists(Path.Combine(directory, name))) throw new InvalidDataException($"更新缺少 {name}。");
        if (SourceRoot == null && !File.Exists(Path.Combine(directory, "pidesk-files.txt")))
            throw new InvalidDataException("发布包缺少安装文件清单，已停止更新。");
        if (AssemblyName.GetAssemblyName(Path.Combine(directory, "PiDesk.dll")).Version?.ToString(3) != Tag[1..])
            throw new InvalidDataException("安装包中的程序版本与发布版本不一致。");
    }

    private static async Task CheckBranchAsync(CancellationToken token)
    {
        if (await GitAsync(token, "rev-parse", "--show-prefix") != "" ||
            await GitAsync(token, "branch", "--show-current") != "main" ||
            await GitAsync(token, "status", "--porcelain", "--untracked-files=normal") != "")
            throw new InvalidOperationException("自动更新需要干净的 main 分支。请先处理本地改动并切换到 main。");
    }

    private static Task<string> GitAsync(CancellationToken token, params string[] args) => RunAsync(SourceRoot!, "git.exe", token, args);

    private static async Task<string> RunAsync(string directory, string command, CancellationToken token, params string[] args)
    {
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException($"无法启动 {command}。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        var output = (await stdout).Trim();
        var error = (await stderr).Trim();
        if (process.ExitCode != 0)
            throw new IOException($"{command} 执行失败。\n{(error.Length > 0 ? error : output)}");
        return output;
    }

    internal static Process Install(string stage)
    {
        using var panel = Process.GetCurrentProcess();
        var info = new ProcessStartInfo("powershell.exe")
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = stage,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(stage, "install-update.ps1"),
                "-CallerPid", panel.Id.ToString(), "-Started", panel.StartTime.ToUniversalTime().Ticks.ToString(),
                "-Destination", Path.TrimEndingDirectorySeparator(InstallDir.FullName) },
        };
        return Process.Start(info) ?? throw new IOException("无法启动 PiDesk 更新程序。");
    }
}
