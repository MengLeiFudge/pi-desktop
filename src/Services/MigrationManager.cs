using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiDesk;

internal sealed record ExportPackageResult(string ZipPath, int FileCount, string Output);
internal enum CpaAuthSeedStatus { AlreadyConfigured, Seeded, NotFound, SkippedInvalidExisting }
internal sealed record ImportConfigResult(int ImportedCount, int SkippedPrivateCount, string? BackupDir, CpaAuthSeedStatus CpaAuthStatus, string? CpaAuthSource);

internal static class MigrationManager
{
    private static readonly string[] PrivatePrefixes =
    [
        "sessions/",
        "collab/",
        "clipboard-images/",
        "install/",
        "dist/",
        ".codex/",
    ];

    private static readonly HashSet<string> PrivateFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "auth.json",
        "models-store.json",
        "MANIFEST.txt",
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mjs",
        ".cmd",
        ".ps1",
        ".sh",
        ".json",
        ".md",
    };

    public static string DefaultConfigExportDir() => Path.Combine(Shell.AgentDir, "dist");

    public static string DefaultExeExportDir()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "PiDesk.csproj")))
                return Path.Combine(folder.FullName, "dist");
        }
        var parent = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return Path.Combine(parent?.FullName ?? AppContext.BaseDirectory, "dist");
    }

    public static ExportPackageResult ExportExe(string targetDirectory)
    {
        var sourceDir = Path.GetFullPath(AppContext.BaseDirectory);
        var outDir = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(outDir);

        const string internalRoot = "PiDesk";
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var zipPath = Path.Combine(outDir, $"PiDesk-{stamp}.zip");
        var tempZip = Path.Combine(Path.GetTempPath(), $"pidesk-export-{Guid.NewGuid():N}.zip");
        var count = 0;

        try
        {
            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(sourceDir, file);
                    if (ShouldSkipExeFile(rel)) continue;
                    var entryName = $"{internalRoot}/{rel.Replace('\\', '/')}";
                    archive.CreateEntryFromFile(file, entryName, CompressionLevel.Optimal);
                    count += 1;
                }
            }

            if (count == 0)
                throw new InvalidOperationException($"当前运行目录没有可打包的 PiDesk 文件：{sourceDir}");

            File.Copy(tempZip, zipPath, overwrite: true);
            return new ExportPackageResult(zipPath, count, "");
        }
        finally
        {
            try
            {
                if (File.Exists(tempZip)) File.Delete(tempZip);
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }

    public static async Task<ExportPackageResult> ExportConfigAsync(string targetDirectory)
    {
        var node = Shell.ResolveNode();
        if (node is null)
            throw new InvalidOperationException("未检测到 Node.js（22+ LTS）。请先安装 Node.js：https://nodejs.org/");

        var packageScript = Path.Combine(Shell.AgentDir, "scripts", "package.mjs");
        if (!File.Exists(packageScript))
            throw new FileNotFoundException($"找不到打包脚本：{packageScript}", packageScript);

        var outDir = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(outDir);

        var start = new ProcessStartInfo(node)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Shell.AgentDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(packageScript);
        start.ArgumentList.Add(outDir);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动配置打包脚本。");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var detail = (stderr + "\n" + stdout).Trim();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail) ? $"打包脚本退出码：{process.ExitCode}" : detail);
        }

        string? zipPath = null;
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "复刻包：";
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                zipPath = line[prefix.Length..].Trim();
                break;
            }
        }
        if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
        {
            zipPath = Directory.EnumerateFiles(outDir, "pi-agent-*.zip")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault() ?? throw new FileNotFoundException($"未在 {outDir} 找到生成的配置压缩包。");
        }

        var count = 0;
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "条目：";
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var parts = line[prefix.Length..].Trim().Split(' ');
            if (parts.Length > 0 && int.TryParse(parts[0], out var parsed)) count = parsed;
            break;
        }

        return new ExportPackageResult(zipPath, count, stdout.Trim());
    }

    public static ImportConfigResult ImportConfig(string zipPath)
    {
        var fullZip = Path.GetFullPath(zipPath);
        if (!File.Exists(fullZip))
            throw new FileNotFoundException($"找不到配置压缩包：{fullZip}", fullZip);

        var agentDir = Path.GetFullPath(Shell.AgentDir);
        var homeDir = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var nodeExe = Shell.ResolveNode();

        using var archive = ZipFile.OpenRead(fullZip);
        var entries = archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name))
            .Select(e => (Entry: e, Normalized: e.FullName.Replace('\\', '/').TrimStart('/')))
            .ToList();

        if (entries.Count == 0)
            throw new InvalidDataException("配置压缩包为空。");

        var prefix = DetectCommonPrefix(entries.Select(x => x.Normalized));
        var mapped = new List<(ZipArchiveEntry Entry, string RelPath)>(entries.Count);
        foreach (var (entry, normalized) in entries)
        {
            var rel = prefix.Length > 0 ? normalized[prefix.Length..] : normalized;
            if (string.IsNullOrEmpty(rel)) continue;
            mapped.Add((entry, rel));
        }

        var hasManifest = mapped.Any(x => string.Equals(x.RelPath, "MANIFEST.txt", StringComparison.OrdinalIgnoreCase));
        var hasAgents = mapped.Any(x => string.Equals(x.RelPath, "AGENTS.md", StringComparison.OrdinalIgnoreCase));
        if (!hasManifest || !hasAgents)
            throw new InvalidDataException("所选压缩包不是有效的 Pi 配置复刻包（缺少 MANIFEST.txt 或 AGENTS.md）。");

        Directory.CreateDirectory(agentDir);
        var agentRootWithSep = agentDir.EndsWith(Path.DirectorySeparatorChar)
            ? agentDir
            : agentDir + Path.DirectorySeparatorChar;

        // 先校验所有条目：统一规范路径、二次过滤私有区并检查目标重复，全部通过后再暂存解包，避免半套覆盖。
        var stageDir = Path.Combine(Path.GetTempPath(), $"pidesk-import-{Guid.NewGuid():N}");
        var stagedFiles = new List<(string StagePath, string DestPath, string RelWin)>();
        var seenDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedPrivate = 0;

        try
        {
            foreach (var (entry, rel) in mapped)
            {
                var relWinRaw = rel.Replace('/', Path.DirectorySeparatorChar);
                var dest = Path.GetFullPath(Path.Combine(agentDir, relWinRaw));
                if (!dest.StartsWith(agentRootWithSep, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"压缩包内包含非法路径：{rel}");

                var canonicalRel = Path.GetRelativePath(agentDir, dest).Replace('\\', '/');
                if (IsPrivatePath(canonicalRel))
                {
                    skippedPrivate += 1;
                    continue;
                }
                if (!seenDestinations.Add(dest))
                    throw new InvalidDataException($"压缩包内包含重复目标路径：{canonicalRel}");

                var relWin = canonicalRel.Replace('/', Path.DirectorySeparatorChar);
                var stagePath = Path.Combine(stageDir, relWin);
                var stageParent = Path.GetDirectoryName(stagePath);
                if (!string.IsNullOrEmpty(stageParent)) Directory.CreateDirectory(stageParent);

                var ext = Path.GetExtension(canonicalRel);
                if (TextExtensions.Contains(ext))
                {
                    using var stream = entry.Open();
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var text = reader.ReadToEnd();
                    text = RestorePlaceholders(text, canonicalRel, ext, agentDir, homeDir, nodeExe);
                    File.WriteAllText(stagePath, text, new UTF8Encoding(false));
                }
                else
                {
                    using var input = entry.Open();
                    using var output = File.Create(stagePath);
                    input.CopyTo(output);
                }

                stagedFiles.Add((stagePath, dest, relWin));
            }

            string? backupDir = null;
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var imported = 0;

            // 逐个原子替换：先写同目录临时文件再改名；任一文件失败就回滚已导入的部分，避免用户拿到半套配置。
            var applied = new List<(string Dest, string? Backup)>();
            try
            {
                foreach (var (stagePath, dest, relWin) in stagedFiles)
                {
                    var destDir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

                    string? backup = null;
                    var temp = $"{dest}.{Guid.NewGuid():N}.import.tmp";
                    try
                    {
                        File.Copy(stagePath, temp);
                        if (File.Exists(dest))
                        {
                            backupDir ??= Path.Combine(agentDir, ".codex", "trash", $"import-backup-{stamp}-{Guid.NewGuid():N}");
                            backup = Path.Combine(backupDir, relWin);
                            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                            File.Replace(temp, dest, backup);
                        }
                        else File.Move(temp, dest);
                    }
                    catch
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                        throw;
                    }

                    applied.Add((dest, backup));
                    imported += 1;
                }
            }
            catch
            {
                RollbackImported(applied, backupDir);
                throw;
            }

            var (authStatus, authSource) = TryEnsureLocalCpaAuth(agentDir, homeDir);
            return new ImportConfigResult(imported, skippedPrivate, backupDir, authStatus, authSource);
        }
        finally
        {
            try
            {
                if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    /// 导入中途失败时把已替换的文件恢复成旧内容、删掉本次新建的文件，避免留下新旧混杂的配置。
    private static void RollbackImported(List<(string Dest, string? Backup)> applied, string? backupDir)
    {
        var failed = new List<string>();
        for (var i = applied.Count - 1; i >= 0; i--)
        {
            var (dest, backup) = applied[i];
            try
            {
                if (backup is null) File.Delete(dest);
                else File.Move(backup, dest, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failed.Add(dest);
            }
        }
        if (failed.Count > 0) throw new IOException($"还原 {failed.Count} 个文件失败。备份位置：{backupDir}。受影响文件：{string.Join(", ", failed)}");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);

    private static (CpaAuthSeedStatus Status, string? Source) TryEnsureLocalCpaAuth(string agentDir, string homeDir)
    {
        var authPath = Path.Combine(agentDir, "auth.json");
        JsonObject? existingRoot = null;
        var authExisted = File.Exists(authPath);
        long origAuthLen = 0;
        DateTime origAuthMtimeUtc = DateTime.MinValue;
        if (authExisted)
        {
            try
            {
                var fi = new FileInfo(authPath);
                origAuthLen = fi.Length;
                origAuthMtimeUtc = fi.LastWriteTimeUtc;
                var parsed = JsonNode.Parse(File.ReadAllText(authPath, Encoding.UTF8));
                if (parsed is not JsonObject obj)
                    return (CpaAuthSeedStatus.SkippedInvalidExisting, authPath);
                existingRoot = obj;
                if (existingRoot["custom"] is not null)
                {
                    if (existingRoot["custom"] is JsonObject customObj
                        && customObj["key"] is JsonValue keyVal
                        && keyVal.TryGetValue<string>(out var existingKey)
                        && !string.IsNullOrWhiteSpace(existingKey))
                    {
                        return (CpaAuthSeedStatus.AlreadyConfigured, null);
                    }
                    // 已有 custom 节点但形状未知（可能包含其他认证字段），绝不整对象覆盖。
                    return (CpaAuthSeedStatus.SkippedInvalidExisting, authPath);
                }
            }
            catch
            {
                // 现有 auth.json 不可读或解析失败时绝不覆盖，避免丢失用户其他提供商凭据。
                return (CpaAuthSeedStatus.SkippedInvalidExisting, authPath);
            }
        }

        string? resolvedKey = null;
        string? resolvedSource = null;

        var envKey = Environment.GetEnvironmentVariable("CPA_API_KEY")?.Trim();
        if (!string.IsNullOrEmpty(envKey))
        {
            resolvedKey = envKey;
            resolvedSource = "环境变量 CPA_API_KEY";
        }
        else
        {
            foreach (var candidate in LocalCpaConfigCandidates(homeDir))
            {
                if (!File.Exists(candidate)) continue;
                try
                {
                    var key = ParseCpaConfigApiKey(File.ReadAllText(candidate, Encoding.UTF8));
                    if (!string.IsNullOrEmpty(key))
                    {
                        resolvedKey = key;
                        resolvedSource = candidate;
                        break;
                    }
                }
                catch
                {
                    // Ignore unreadable candidate files.
                }
            }
        }

        if (string.IsNullOrEmpty(resolvedKey))
            return (CpaAuthSeedStatus.NotFound, null);

        var root = existingRoot ?? new JsonObject();
        root["custom"] = new JsonObject
        {
            ["type"] = "api_key",
            ["key"] = resolvedKey,
        };
        Directory.CreateDirectory(agentDir);
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";

        // Pi AuthStorage 的 proper-lockfile 在 auth.json 旁原子创建 .lock 目录。
        if (new FileInfo(authPath).LinkTarget is not null) return (CpaAuthSeedStatus.SkippedInvalidExisting, authPath);
        var lockPath = authPath + ".lock";
        if (!CreateDirectoryW(lockPath, IntPtr.Zero)) return (CpaAuthSeedStatus.SkippedInvalidExisting, authPath);
        var tmp = $"{authPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            if (authExisted)
            {
                var current = new FileInfo(authPath);
                if (!current.Exists || current.Length != origAuthLen || current.LastWriteTimeUtc != origAuthMtimeUtc)
                    return (CpaAuthSeedStatus.SkippedInvalidExisting, authPath);
                var backup = Path.Combine(agentDir, ".codex", "trash", $"auth-backup-{Guid.NewGuid():N}", "auth.json");
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Replace(tmp, authPath, backup);
            }
            else File.Move(tmp, authPath);
            return (CpaAuthSeedStatus.Seeded, resolvedSource);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (CpaAuthSeedStatus.SkippedInvalidExisting, authPath);
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { Directory.Delete(lockPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static List<string> LocalCpaConfigCandidates(string homeDir)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = Path.GetFullPath(path.Trim());
            if (seen.Add(full)) candidates.Add(full);
        }

        Add(Environment.GetEnvironmentVariable("CPA_CONFIG_PATH"));

        try
        {
            foreach (var proc in Process.GetProcessesByName("cli-proxy-api"))
            {
                using (proc)
                {
                    try
                    {
                        var exe = proc.MainModule?.FileName;
                        var dir = string.IsNullOrEmpty(exe) ? null : Path.GetDirectoryName(exe);
                        if (!string.IsNullOrEmpty(dir)) Add(Path.Combine(dir, "config.yaml"));
                    }
                    catch
                    {
                        // Ignore inaccessible process module details.
                    }
                }
            }
        }
        catch
        {
            // Ignore process enumeration errors.
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(pf)) Add(Path.Combine(pf, "CLIProxyAPI", "config.yaml"));
        if (!string.IsNullOrEmpty(pf86)) Add(Path.Combine(pf86, "CLIProxyAPI", "config.yaml"));
        if (!string.IsNullOrEmpty(localApp)) Add(Path.Combine(localApp, "CLIProxyAPI", "config.yaml"));
        if (!string.IsNullOrEmpty(appData)) Add(Path.Combine(appData, "CLIProxyAPI", "config.yaml"));
        Add(Path.Combine(homeDir, ".cli-proxy-api", "config.yaml"));
        Add(Path.Combine(homeDir, ".cliproxyapi", "config.yaml"));
        Add(Path.Combine(homeDir, "CLIProxyAPI", "config.yaml"));
        return candidates;
    }

    private static string? ParseCpaConfigApiKey(string yamlText)
    {
        var lines = yamlText.Split(["\r\n", "\n"], StringSplitOptions.None);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("api-keys", StringComparison.Ordinal)) continue;
            var rest = line["api-keys".Length..];
            var trimmedKey = rest.TrimStart();
            if (!trimmedKey.StartsWith(':')) continue;

            var inline = StripYamlComment(trimmedKey[1..]).Trim();
            if (inline.StartsWith('[') && inline.EndsWith(']'))
            {
                var inner = inline[1..^1].Trim();
                if (inner.Length == 0) return null;
                foreach (var part in inner.Split(','))
                {
                    var value = UnquoteYamlScalar(part);
                    if (!string.IsNullOrEmpty(value)) return value;
                }
                return null;
            }
            if (inline.Length > 0)
            {
                var value = UnquoteYamlScalar(inline);
                if (!string.IsNullOrEmpty(value)) return value;
            }

            for (var j = i + 1; j < lines.Length; j++)
            {
                var next = lines[j];
                if (string.IsNullOrWhiteSpace(next) || next.TrimStart().StartsWith('#')) continue;
                if (!char.IsWhiteSpace(next[0])) break;

                var t = next.TrimStart();
                if (!t.StartsWith('-')) continue;
                if (t.Length > 1 && !char.IsWhiteSpace(t[1])) continue;
                var value = UnquoteYamlScalar(t[1..]);
                if (!string.IsNullOrEmpty(value)) return value;
            }
            return null;
        }
        return null;
    }

    private static string StripYamlComment(string raw)
    {
        char? quote = null;
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (quote == '"')
            {
                if (ch == '\\' && i + 1 < raw.Length) { i++; continue; }
                if (ch == '"') quote = null;
            }
            else if (quote == '\'')
            {
                if (ch == '\'')
                {
                    if (i + 1 < raw.Length && raw[i + 1] == '\'') { i++; continue; }
                    quote = null;
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (ch == '#' && (i == 0 || char.IsWhiteSpace(raw[i - 1])))
            {
                return raw[..i];
            }
        }
        return raw;
    }

    private static string UnquoteYamlScalar(string raw)
    {
        var trimmed = StripYamlComment(raw).Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            return trimmed[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\").Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
            return trimmed[1..^1].Replace("''", "'").Trim();
        return trimmed;
    }

    private static string RestorePlaceholders(string text, string relPath, string ext, string agentDir, string homeDir, string? nodeExe)
    {
        if (string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
        {
            var agentJson = agentDir.Replace("\\", "\\\\", StringComparison.Ordinal);
            var homeJson = homeDir.Replace("\\", "\\\\", StringComparison.Ordinal);
            var restored = text.Replace("%AGENT_DIR%", agentJson, StringComparison.Ordinal)
                .Replace("%HOME%", homeJson, StringComparison.Ordinal);

            if (string.Equals(relPath, "pi-lsp.json", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(nodeExe))
            {
                try
                {
                    var root = JsonNode.Parse(restored);
                    if (root?["servers"] is JsonObject servers)
                    {
                        foreach (var lang in new[] { "typescript", "python" })
                        {
                            if (servers[lang]?["command"] is JsonArray cmd && cmd.Count > 0)
                                cmd[0] = nodeExe;
                        }
                        restored = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
                    }
                }
                catch (JsonException)
                {
                }
            }
            return restored;
        }

        return text.Replace("%AGENT_DIR%", agentDir, StringComparison.Ordinal)
            .Replace("%HOME%", homeDir, StringComparison.Ordinal);
    }

    private static string DetectCommonPrefix(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        if (list.Count == 0) return "";
        var firstSlash = list[0].IndexOf('/');
        if (firstSlash <= 0) return "";
        var candidate = list[0][..(firstSlash + 1)];
        return list.All(p => p.StartsWith(candidate, StringComparison.Ordinal)) ? candidate : "";
    }

    private static bool IsPrivatePath(string rel)
    {
        if (PrivateFiles.Contains(rel)) return true;
        return PrivatePrefixes.Any(prefix => rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldSkipExeFile(string relPath)
    {
        var normalized = relPath.Replace('\\', '/');
        if (normalized.StartsWith("dist/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".codex/", StringComparison.OrdinalIgnoreCase))
            return true;
        if (normalized.Equals("broker.sha256", StringComparison.OrdinalIgnoreCase)) return false;
        var ext = Path.GetExtension(normalized);
        return ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".sha256", StringComparison.OrdinalIgnoreCase);
    }
}
