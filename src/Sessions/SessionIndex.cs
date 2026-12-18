using System.IO;

namespace PiDesk;

/// 一条会话：文件路径、所属目录、显示用的标题和首句。
public sealed class SessionItem
{
    public required string File { get; init; }
    public required string Id { get; init; }
    public required string Cwd { get; init; }
    /// 行首的名字；Pi 自己起的名字就是首句截断，那种留空，跟网页一致。
    public required string Title { get; init; }
    /// 第二行：第一条用户消息。
    public string Detail { get; init; } = "";
    /// 顶栏标题用的名字：没名字就用首句顶着。
    public required string Caption { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// 一个工作区：同一个目录下的所有会话。
public sealed class WorkspaceItem
{
    public required string Cwd { get; init; }
    public required string Name { get; init; }
    public List<SessionItem> Sessions { get; } = new();
}

/// 读 Pi 的会话目录。严格只读每个文件的轻量头尾（<= 16KB + 16KB）并持久化索引缓存，绝不整份扫描大文件。
public static partial class Sessions
{
    private static readonly object Sync = new();

    private static long _dataVersion;
    private static Dictionary<string, SessionItem>? _snapshot;
    private static readonly Dictionary<string, List<SessionItem>> ByWorkspace = new(StringComparer.OrdinalIgnoreCase);

    public static string AgentDir =>
        App.IsolatedHome is { } home ? Path.Combine(home, "agent") :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pi", "agent");

    public static string Root => Path.Combine(AgentDir, "sessions");

    /// 会话索引或归档状态每次发生可见变化都会递增，界面据此判断是否需要重画。
    public static long DataVersion => Interlocked.Read(ref _dataVersion);

    private static void BumpDataVersion() => Interlocked.Increment(ref _dataVersion);

    /// LoadCore 只读取 Root/&lt;工作区&gt;/*.jsonl。Root 下的其他内容（如 permission-forwarding 心跳文件）
    /// 频繁重写，不能触发全量重扫。relativePath 为相对 Root 的路径；为空时无法判断，按相关处理。
    public static bool AffectsScan(WatcherChangeTypes change, string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return true;
        var parts = relativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            // 工作区目录的增删改名；目录 LastWrite 变化只是子项写入的回声，由第二层事件覆盖。
            1 => change != WatcherChangeTypes.Changed,
            2 => parts[1].EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    /// 只有 Root/&lt;工作区&gt;/&lt;会话&gt;.jsonl 这一层的单文件变化能走增量刷新；目录变化交给全量扫描。
    public static bool IsIncrementalPath(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return false;
        var parts = relativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && parts[1].EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
    }

    public static List<WorkspaceItem> Load()
    {
        lock (Sync) return LoadCore();
    }

    /// 只重读 watcher 报告变化的会话文件并更新内存快照；任何无法局部确认的情况都返回 null，让调用方回退全量扫描。
    public static List<WorkspaceItem>? LoadChanged(IReadOnlyCollection<string> relativePaths)
    {
        lock (Sync)
        {
            var snapshot = _snapshot;
            if (snapshot is null || relativePaths.Count == 0) return null;
            var root = Path.GetFullPath(Root);
            var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            var updates = new List<(string File, SessionItem? Item)>(relativePaths.Count);
            foreach (var relative in relativePaths)
            {
                if (!IsIncrementalPath(relative)) return null;
                var fullPath = Path.GetFullPath(Path.Combine(root, relative));
                if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) return null;
                // 文件已消失或读取失败时无法判断是删除、改名还是暂时占用，统一回退全量扫描。
                if (!File.Exists(fullPath)) return null;
                SessionItem? item;
                try
                {
                    item = Describe(fullPath);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
                if (item is not null) AutoUnarchiveIfNewMessage(item);
                updates.Add((fullPath, item));
            }

            var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (file, item) in updates)
            {
                snapshot.TryGetValue(file, out var previous);
                if (previous is not null && item is not null && SameVisible(previous, item)) continue;
                if (previous is not null) affected.Add(previous.Cwd);
                if (item is not null) affected.Add(item.Cwd);
                replaced.Add(file);
            }
            if (affected.Count > 0)
            {
                foreach (var cwd in affected)
                    if (ByWorkspace.TryGetValue(cwd, out var group)) group.RemoveAll(s => replaced.Contains(s.File));
                foreach (var (file, item) in updates)
                {
                    if (!replaced.Contains(file)) continue;
                    if (item is null) snapshot.Remove(file);
                    else
                    {
                        snapshot[file] = item;
                        AddToWorkspace(item);
                    }
                }
                foreach (var cwd in affected)
                {
                    var group = ByWorkspace[cwd];
                    if (group.Count == 0) ByWorkspace.Remove(cwd);
                    else group.Sort(NewestFirst);
                }
                BumpDataVersion();
            }

            FlushNames();
            FlushArchived();
            FlushIndex(force: false);
            return CopyWorkspaces();
        }
    }

    private static List<WorkspaceItem> LoadCore()
    {
        // 根目录枚举失败时抛出，让调用方保留上次完整快照而非误清空侧栏。
        List<string> dirs;
        try { dirs = Directory.GetDirectories(Root).ToList(); }
        catch (DirectoryNotFoundException)
        {
            ReplaceSnapshot(new(StringComparer.OrdinalIgnoreCase));
            return new();
        }

        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scannedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var snapshot = new Dictionary<string, SessionItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            // 任一目录读取失败时由调用方保留上一次完整快照并重试。
            var files = Directory.GetFiles(dir, "*.jsonl");
            scannedDirs.Add(Path.GetFullPath(dir));

            foreach (var file in files)
            {
                seenFiles.Add(file);
                SessionItem? item;
                try
                {
                    item = Describe(file);
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }

                if (item is null) continue;
                AutoUnarchiveIfNewMessage(item);
                snapshot[file] = item;
            }
        }

        PruneDeletedEntries(seenFiles, scannedDirs);
        ReplaceSnapshot(snapshot);
        FlushNames();
        FlushArchived();
        FlushIndex(force: false);

        return CopyWorkspaces();
    }

    private static void ReplaceSnapshot(Dictionary<string, SessionItem> next)
    {
        var changed = _snapshot is null || _snapshot.Count != next.Count;
        if (!changed)
        {
            foreach (var (file, item) in next)
            {
                if (!_snapshot!.TryGetValue(file, out var previous) || !SameVisible(previous, item))
                {
                    changed = true;
                    break;
                }
            }
        }
        _snapshot = next;
        if (!changed) return;
        ByWorkspace.Clear();
        foreach (var item in next.Values) AddToWorkspace(item);
        foreach (var group in ByWorkspace.Values) group.Sort(NewestFirst);
        BumpDataVersion();
    }

    private static bool SameVisible(SessionItem left, SessionItem right) =>
        string.Equals(left.File, right.File, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Id, right.Id, StringComparison.Ordinal)
        && string.Equals(left.Cwd, right.Cwd, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Title, right.Title, StringComparison.Ordinal)
        && string.Equals(left.Detail, right.Detail, StringComparison.Ordinal)
        && string.Equals(left.Caption, right.Caption, StringComparison.Ordinal)
        && left.UpdatedAt == right.UpdatedAt;

    private static void AddToWorkspace(SessionItem item)
    {
        if (!ByWorkspace.TryGetValue(item.Cwd, out var group)) ByWorkspace[item.Cwd] = group = new();
        group.Add(item);
    }

    private static int NewestFirst(SessionItem a, SessionItem b) => b.UpdatedAt.CompareTo(a.UpdatedAt);

    // 界面在删除会话后会立即修改列表，索引只共享不可变的会话条目。
    private static List<WorkspaceItem> CopyWorkspaces()
    {
        var list = new List<WorkspaceItem>(ByWorkspace.Count);
        foreach (var (cwd, group) in ByWorkspace)
        {
            var workspace = new WorkspaceItem { Cwd = cwd, Name = FolderName(cwd) };
            workspace.Sessions.AddRange(group);
            list.Add(workspace);
        }
        list.Sort((a, b) =>
        {
            var latestA = a.Sessions.Count > 0 ? a.Sessions[0].UpdatedAt : DateTime.MinValue;
            var latestB = b.Sessions.Count > 0 ? b.Sessions[0].UpdatedAt : DateTime.MinValue;
            var cmp = latestB.CompareTo(latestA);
            return cmp != 0 ? cmp : string.Compare(a.Cwd, b.Cwd, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    private static bool CanPrunePath(string path, HashSet<string> seenFiles, HashSet<string> scannedDirs)
    {
        if (seenFiles.Contains(path)) return false;
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent)) return false;
        var fullParent = Path.GetFullPath(parent);
        // 仅清理已完整扫描成功的目录内确认不存在的文件；未完整扫描或暂不可达的目录绝不误清用户归档和名称。
        return scannedDirs.Contains(fullParent) && !File.Exists(path);
    }

    private static void PruneDeletedEntries(HashSet<string> seenFiles, HashSet<string> scannedDirs)
    {
        var staleCache = Cache.Keys.Where(k => CanPrunePath(k, seenFiles, scannedDirs)).ToList();
        foreach (var k in staleCache)
        {
            Cache.Remove(k);
            _indexDirty = true;
        }

        var staleNames = Names.Keys.Where(k => CanPrunePath(k, seenFiles, scannedDirs)).ToList();
        foreach (var k in staleNames)
        {
            Names.Remove(k);
            _namesDirty = true;
        }

        lock (ArchivedSync)
        {
            var staleArchived = Archived.Keys.Where(k => CanPrunePath(k, seenFiles, scannedDirs)).ToList();
            foreach (var k in staleArchived)
            {
                Archived.Remove(k);
                _archivedDirty = true;
            }
        }

        lock (McpCreatedSync)
        {
            var staleMcp = McpCreated.Where(k => CanPrunePath(k, seenFiles, scannedDirs)).ToList();
            foreach (var k in staleMcp)
            {
                McpCreated.Remove(k);
                _mcpCreatedDirty = true;
            }
        }
    }

    public static void Forget(string file)
    {
        lock (Sync)
        {
            Cache.Remove(file);
            _snapshot = null;
            BumpDataVersion();
        }
    }

    /// 手动刷新时丢掉所有按 (大小, 修改时间) 缓存的结果，强制重读磁盘。
    public static void ClearCache()
    {
        lock (Sync)
        {
            Cache.Clear();
            _snapshot = null;
            BumpDataVersion();
        }
    }

    public static string FolderName(string cwd)
    {
        var trimmed = cwd.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? cwd : name;
    }

    public static void FlushAll()
    {
        lock (Sync)
        {
            FlushNames();
            FlushArchived();
            FlushMcpCreated();
            FlushIndex(force: true);
        }
    }
}
