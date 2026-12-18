using System.IO;
using System.Text.Json;
using System.Windows.Interop;

namespace PiDesk;

internal sealed partial class TerminalHost : HwndHost
{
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

    private TerminalWindow? _active;
    private bool _hostMinimized;
    private bool _externalScanComplete;
    private string _lastStateJson = "";

    public event Action<string, string>? SessionRebound;
    public event Action<string>? Alert;
    public event Action<string, string>? StartFailed;
    public event Action<string>? BackgroundStartFailed;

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

    public string? RestartKey(string key, bool activate = true)
    {
        if (!_windows.TryGetValue(key, out var window) || window.Kind is TerminalKind.Update or TerminalKind.Check) return null;
        var show = activate || ReferenceEquals(_active, window);
        var oldTag = window.Tag;
        CloseKey(key);
        if (_windows.ContainsKey(key)) return null;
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
            .Select(w => new RestartTarget(w.Key, w.Cwd, w.Kind, w.SessionFile, ReferenceEquals(_active, w), w.CreatedByMcp))
            .ToList();

    private bool FlushClosing()
    {
        _closing.RemoveAll(TryCloseWindow);
        return _closing.Count == 0;
    }

    public bool SyncWindows(IReadOnlySet<string>? visibleSessions = null, bool forceExternalScan = true)
    {
        PollLegacyClose();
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
        // 首条消息落盘前，Pi 已在终端状态中公布预分配的会话路径。
        bool MatchesFile(TerminalWindow window) => string.IsNullOrWhiteSpace(sessionFile)
            || string.Equals(window.SessionFile ?? ReadTermStatus(window.Tag)?.File, sessionFile, StringComparison.OrdinalIgnoreCase);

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
            return matched is not null && MatchesFile(matched) ? matched.Key : null;
        }

        if (!string.IsNullOrWhiteSpace(key) && _windows.TryGetValue(key, out var byKey) && !byKey.Exited)
            return MatchesFile(byKey) ? byKey.Key : null;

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
