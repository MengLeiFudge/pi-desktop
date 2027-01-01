using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PiDesk;

internal sealed partial class TerminalHost
{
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
            // 旧 PID 可能已分配给受保护的系统进程，先用进程名排除它，再查询退出状态。
            if (!string.Equals(proc.ProcessName, "node", StringComparison.OrdinalIgnoreCase) || proc.HasExited)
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

    private FileSystemWatcher? _statusWatcher;
    private int _statusChanged = 1;
    private int _statusWatchFailed;

    private void WatchStatusFiles()
    {
        if (Interlocked.Exchange(ref _statusWatchFailed, 0) != 0)
        {
            _statusWatcher?.Dispose();
            _statusWatcher = null;
        }
        if (_statusWatcher != null || _disposed || !Directory.Exists(TermsDir)) return;
        try
        {
            _statusWatcher = new FileSystemWatcher(TermsDir, "*.wt.json");
            FileSystemEventHandler changed = (_, _) => Interlocked.Exchange(ref _statusChanged, 1);
            _statusWatcher.Created += changed;
            _statusWatcher.Changed += changed;
            _statusWatcher.Deleted += changed;
            _statusWatcher.Renamed += (_, _) => Interlocked.Exchange(ref _statusChanged, 1);
            _statusWatcher.Error += (_, _) => Interlocked.Exchange(ref _statusWatchFailed, 1);
            _statusWatcher.EnableRaisingEvents = true;
            _statusChanged = 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _statusWatcher?.Dispose();
            _statusWatcher = null;
            TerminalWindow.Log($"终端目录监听失败，使用定期检查。{error.Message}");
        }
    }

    private bool ScanExternalTerms(bool force, string? sessionFile = null)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastExternalScanUtc < TimeSpan.FromSeconds(4)) return _externalScanComplete;
        WatchStatusFiles();
        var changed = Interlocked.Exchange(ref _statusChanged, 0) != 0;
        if (!force && !changed && _statusWatcher != null && _externalByFile.Count == 0 && _externalScanComplete
            && now - _lastExternalScanUtc < TimeSpan.FromMinutes(1)) return true;
        var tracked = _windows.Values.Concat(_closing).Select(w => w.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var next = new Dictionary<string, List<ExternalTermInfo>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var complete = true;
        var targetVerified = true;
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
                bool verified;
                try
                {
                    verified = IsVerifiedPiNodeProcess(pid, live.ProcStartMs, info.LastWriteTimeUtc);
                }
                catch (Win32Exception)
                {
                    // 无法核实的进程仍可能在写入。保留全量操作的保护，仅允许打开无关会话。
                    complete = false;
                    if (string.Equals(file, sessionFile, StringComparison.OrdinalIgnoreCase)) targetVerified = false;
                    continue;
                }
                if (!verified)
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
        _externalScanComplete = complete;
        return sessionFile is null ? complete : targetVerified;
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
        if (!ScanExternalTerms(force: true, sessionFile)) return ExternalTakeoverResult.UnknownError;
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
        if (!ScanExternalTerms(force: true, sessionFile) || _externalByFile.ContainsKey(sessionFile)) return ExternalTakeoverResult.UnknownError;
        return ExternalTakeoverResult.Clear;
    }
}
