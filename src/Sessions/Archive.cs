using System.IO;
using System.Text.Json;

namespace PiDesk;

public static partial class Sessions
{
    private static readonly object ArchivedSync = new();
    private static readonly object McpCreatedSync = new();

    private static readonly string ArchivedPath = Path.Combine(App.Runtime, "archived-sessions.json");

    private static readonly string McpCreatedPath = Path.Combine(App.Runtime, "mcp-sessions.json");

    private static readonly Dictionary<string, DateTime> Archived = LoadArchived();
    private static readonly HashSet<string> McpCreated = LoadMcpCreated();
    private static bool _archivedDirty;
    private static bool _mcpCreatedDirty;
    private static bool _archivedLoadUnreliable;
    private static bool _mcpCreatedLoadUnreliable;

    public static bool IsArchived(string? file)
    {
        if (string.IsNullOrEmpty(file)) return false;
        lock (ArchivedSync) return Archived.ContainsKey(file);
    }

    public static HashSet<string> SnapshotArchived()
    {
        lock (ArchivedSync) return new HashSet<string>(Archived.Keys, StringComparer.OrdinalIgnoreCase);
    }

    public static bool SetArchived(string file, bool archived, DateTime? sessionUpdatedAt = null)
    {
        lock (ArchivedSync)
        {
            var hadEntry = Archived.TryGetValue(file, out var previous);
            var wasDirty = _archivedDirty;
            if (archived)
            {
                var baseline = DateTime.UtcNow;
                if (sessionUpdatedAt is { } updated)
                {
                    var updatedUtc = updated.ToUniversalTime();
                    if (updatedUtc > baseline) baseline = updatedUtc;
                }
                Archived[file] = baseline;
            }
            else
            {
                Archived.Remove(file);
            }
            _archivedDirty = true;
            if (FlushArchivedLocked())
            {
                if (archived != hadEntry || archived) BumpDataVersion();
                return true;
            }
            // 落盘失败就恢复原状，界面不会显示一个磁盘上并不存在的归档结果。
            if (hadEntry) Archived[file] = previous;
            else Archived.Remove(file);
            _archivedDirty = wasDirty;
            return false;
        }
    }

    public static bool IsCreatedByMcp(string? file)
    {
        if (string.IsNullOrWhiteSpace(file)) return false;
        lock (McpCreatedSync) return McpCreated.Contains(file);
    }

    public static void MarkCreatedByMcp(string file)
    {
        if (string.IsNullOrWhiteSpace(file)) return;
        lock (McpCreatedSync)
        {
            if (!McpCreated.Add(file)) return;
            _mcpCreatedDirty = true;
            FlushMcpCreatedLocked();
        }
    }

    public static List<SessionItem> SelectBatchTargets(
        IEnumerable<WorkspaceItem> workspaces,
        int days,
        bool permanentDelete,
        bool onlyArchived,
        ISet<string> openFiles)
    {
        lock (ArchivedSync)
        {
            var cutoff = days > 0 ? DateTime.Now.AddDays(-days) : (DateTime?)null;
            var list = new List<SessionItem>();
            foreach (var workspace in workspaces)
            {
                foreach (var session in workspace.Sessions)
                {
                    if (openFiles.Contains(session.File)) continue;
                    if (cutoff is { } limit && session.UpdatedAt >= limit) continue;
                    var isArchived = Archived.ContainsKey(session.File);
                    if (!permanentDelete)
                    {
                        if (isArchived) continue;
                    }
                    else if (onlyArchived && !isArchived)
                    {
                        continue;
                    }
                    list.Add(session);
                }
            }
            return list;
        }
    }

    public static int ArchiveMany(IEnumerable<SessionItem> targets)
    {
        lock (Sync)
        {
            lock (ArchivedSync)
            {
                var nowUtc = DateTime.UtcNow;
                var added = new List<string>();
                foreach (var session in targets)
                {
                    if (Archived.ContainsKey(session.File)) continue;
                    // 只做一次存在性检查：文件已被移走或删掉就不留幽灵归档条目。
                    if (!File.Exists(session.File)) continue;
                    var baseline = session.UpdatedAt.ToUniversalTime();
                    Archived[session.File] = baseline > nowUtc ? baseline : nowUtc;
                    added.Add(session.File);
                }
                if (added.Count == 0) return 0;
                var wasDirty = _archivedDirty;
                _archivedDirty = true;
                if (FlushArchivedLocked())
                {
                    BumpDataVersion();
                    return added.Count;
                }
                // 落盘失败就撤销内存改动并如实返回 0，不把没保存的归档报成成功。
                foreach (var file in added) Archived.Remove(file);
                _archivedDirty = wasDirty;
                return 0;
            }
        }
    }

    /// 批量取消归档，一次落盘；落盘失败时恢复原条目并返回 0。
    public static int UnarchiveMany(IEnumerable<string> files)
    {
        lock (ArchivedSync)
        {
            var removed = new List<(string File, DateTime Baseline)>();
            foreach (var file in files)
                if (Archived.Remove(file, out var baseline)) removed.Add((file, baseline));
            if (removed.Count == 0) return 0;
            var wasDirty = _archivedDirty;
            _archivedDirty = true;
            if (FlushArchivedLocked())
            {
                BumpDataVersion();
                return removed.Count;
            }
            foreach (var (file, baseline) in removed) Archived[file] = baseline;
            _archivedDirty = wasDirty;
            return 0;
        }
    }

    private static void AutoUnarchiveIfNewMessage(SessionItem item)
    {
        lock (ArchivedSync)
        {
            if (!Archived.TryGetValue(item.File, out var archivedAtUtc)) return;
            if (item.UpdatedAt.ToUniversalTime() > archivedAtUtc)
            {
                Archived.Remove(item.File);
                _archivedDirty = true;
                BumpDataVersion();
            }
        }
    }

    private static void FlushArchived()
    {
        lock (ArchivedSync) FlushArchivedLocked();
    }

    /// 返回 false 表示这次归档状态没有落到磁盘（调用方必须如实回报失败）。
    private static bool FlushArchivedLocked()
    {
        if (!_archivedDirty) return true;
        if (_archivedLoadUnreliable) return false;
        try
        {
            var dir = Path.GetDirectoryName(ArchivedPath)!;
            Directory.CreateDirectory(dir);
            var temp = $"{ArchivedPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Archived));
            File.Move(temp, ArchivedPath, overwrite: true);
            _archivedDirty = false;
            return true;
        }
        catch (Exception)
        {
            // 保留 _archivedDirty，让下次写入重试
            return false;
        }
    }

    private static Dictionary<string, DateTime> LoadArchived()
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(ArchivedPath));
            if (parsed is null) throw new JsonException("归档索引为空。");
            foreach (var pair in parsed)
                map[pair.Key] = pair.Value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(pair.Value, DateTimeKind.Utc) : pair.Value.ToUniversalTime();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _archivedLoadUnreliable = true;
            TerminalWindow.Log($"无法读取归档索引，保留原文件：{error.Message}");
        }
        return map;
    }

    private static void FlushMcpCreated()
    {
        lock (McpCreatedSync) FlushMcpCreatedLocked();
    }

    private static bool FlushMcpCreatedLocked()
    {
        if (!_mcpCreatedDirty) return true;
        if (_mcpCreatedLoadUnreliable) return false;
        try
        {
            var dir = Path.GetDirectoryName(McpCreatedPath)!;
            Directory.CreateDirectory(dir);
            var temp = $"{McpCreatedPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(McpCreated.ToArray()));
            File.Move(temp, McpCreatedPath, overwrite: true);
            _mcpCreatedDirty = false;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static HashSet<string> LoadMcpCreated()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var parsed = JsonSerializer.Deserialize<string[]>(File.ReadAllText(McpCreatedPath));
            if (parsed is null) throw new JsonException("MCP 会话归属清单为空。");
            foreach (var path in parsed)
            {
                if (!string.IsNullOrWhiteSpace(path)) set.Add(path);
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _mcpCreatedLoadUnreliable = true;
            TerminalWindow.Log($"无法读取 MCP 会话归属清单，保留原文件：{error.Message}");
        }
        return set;
    }
}
