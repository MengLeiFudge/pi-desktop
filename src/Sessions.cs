using System.IO;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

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
public static class Sessions
{
    private const int HeadBytes = 16 * 1024;
    private const int HeadFallbackBytes = 64 * 1024;
    private const int TailBytes = 16 * 1024;

    private static readonly Regex NameSuffix = new(@"\s*·\s*[0-9A-Za-z-]+$", RegexOptions.Compiled);
    private static readonly Regex Ellipsis = new(@"[…]+$", RegexOptions.Compiled);
    private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    private static readonly object Sync = new();
    private static readonly object ArchivedSync = new();
    private static readonly object McpCreatedSync = new();
    private static readonly string IndexPath = Path.Combine(App.Storage, "session-index.json");

    private static readonly Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)> Cache = LoadIndex();

    private static readonly string NamesPath = Path.Combine(App.Runtime, "session-names.json");

    private static readonly string ArchivedPath = Path.Combine(App.Runtime, "archived-sessions.json");

    private static readonly string McpCreatedPath = Path.Combine(App.Runtime, "mcp-sessions.json");

    private static readonly Dictionary<string, string> Names = LoadNames();
    private static readonly Dictionary<string, DateTime> Archived = LoadArchived();
    private static readonly HashSet<string> McpCreated = LoadMcpCreated();
    private static readonly TimeSpan IndexFlushInterval = TimeSpan.FromSeconds(15);
    private static DateTime _lastIndexFlushUtc = DateTime.MinValue;
    private static bool _namesDirty;
    private static bool _archivedDirty;
    private static bool _mcpCreatedDirty;
    private static bool _indexDirty;
    private static bool _legacyTrashMigrated;
    private static bool _archivedLoadUnreliable;
    private static bool _mcpCreatedLoadUnreliable;

    public static string AgentDir =>
        Environment.GetEnvironmentVariable("PI_DESK_PREVIEW_HOME") is { } home ? Path.Combine(home, "agent") :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pi", "agent");

    public static string Root => Path.Combine(AgentDir, "sessions");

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

    public static List<WorkspaceItem> Load()
    {
        lock (Sync) return LoadCore();
    }

    private static List<WorkspaceItem> LoadCore()
    {
        if (Environment.GetEnvironmentVariable("PI_DESK_PREVIEW_HOME") is null) MigrateLegacyTrashOnce();
        var byDir = new Dictionary<string, WorkspaceItem>(StringComparer.OrdinalIgnoreCase);

        // 根目录枚举失败时抛出，让调用方保留上次完整快照而非误清空侧栏。
        List<string> dirs;
        try { dirs = Directory.GetDirectories(Root).ToList(); }
        catch (DirectoryNotFoundException) { return new(); }

        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scannedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                if (!byDir.TryGetValue(item.Cwd, out var workspace))
                {
                    workspace = new WorkspaceItem { Cwd = item.Cwd, Name = FolderName(item.Cwd) };
                    byDir[item.Cwd] = workspace;
                }
                workspace.Sessions.Add(item);
            }
        }

        PruneDeletedEntries(seenFiles, scannedDirs);
        FlushNames();
        FlushArchived();
        FlushIndex(force: false);

        var list = byDir.Values.ToList();
        foreach (var workspace in list)
        {
            workspace.Sessions.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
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
            if (FlushArchivedLocked()) return true;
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
                if (FlushArchivedLocked()) return added.Count;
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
            if (FlushArchivedLocked()) return removed.Count;
            foreach (var (file, baseline) in removed) Archived[file] = baseline;
            _archivedDirty = wasDirty;
            return 0;
        }
    }

    public static SessionItem? DescribeSingle(string file)
    {
        lock (Sync)
        {
            try { return Describe(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    public sealed record DeleteCandidate(string File, long ExpectedLength, DateTime ExpectedMtimeUtc);

    private enum DeleteOutcome { Deleted, Missing, Changed, Failed }

    private const int FileDispositionInfoClass = 4;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool DeleteFile;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle handle, int fileInformationClass, ref FileDispositionInfo info, int bufferSize);

    /// 在同一个句柄上校验长度与修改时间并置删除位，彻底避开路径被替换或期间又被追加消息的竞态。
    /// 只有读写共享被拒绝（Pi 仍持有写句柄）时才算「期间发生变化」跳过，绝不强删。
    private static DeleteOutcome TryDeleteUnchanged(string file, long? expectedLength, DateTime? expectedMtimeUtc)
    {
        try
        {
            const uint readAndDelete = 0x80000000 | 0x00010000;
            using var handle = CreateFileW(file, readAndDelete, FileShare.Read, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
            if (handle.IsInvalid) return Marshal.GetLastWin32Error() switch
            {
                ErrorFileNotFound or ErrorPathNotFound => DeleteOutcome.Missing,
                32 or 33 => DeleteOutcome.Changed,
                _ => DeleteOutcome.Failed,
            };
            if ((expectedLength is { } length && length != RandomAccess.GetLength(handle)) ||
                (expectedMtimeUtc is { } mtime && mtime != File.GetLastWriteTimeUtc(handle)))
            {
                return DeleteOutcome.Changed;
            }
            // 按当前句柄置删除位：即使路径随后被换成别的文件，也不会误删后来者。
            var disposition = new FileDispositionInfo { DeleteFile = true };
            if (SetFileInformationByHandle(handle, FileDispositionInfoClass, ref disposition, Marshal.SizeOf<FileDispositionInfo>()))
                return DeleteOutcome.Deleted;
            var error = Marshal.GetLastWin32Error();
            return error is ErrorFileNotFound or ErrorPathNotFound ? DeleteOutcome.Missing : DeleteOutcome.Failed;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return DeleteOutcome.Missing;
        }
        catch (IOException)
        {
            // 共享冲突或被占用：会话文件正在被写入，按发生变化跳过。
            return DeleteOutcome.Changed;
        }
        catch (Exception)
        {
            return DeleteOutcome.Failed;
        }
    }

    /// 删除成功后同步丢掉索引、归档与名字缓存，避免下次写盘时把幽灵条目带回去。
    private static void ForgetTracking(string file)
    {
        if (Cache.Remove(file)) _indexDirty = true;
        lock (ArchivedSync)
        {
            if (Archived.Remove(file)) _archivedDirty = true;
        }
        lock (McpCreatedSync)
        {
            if (McpCreated.Remove(file)) _mcpCreatedDirty = true;
        }
        if (Names.Remove(file)) _namesDirty = true;
    }

    public static (List<string> Removed, int Deleted, int Skipped, int Failed) DeleteManyPermanently(IEnumerable<DeleteCandidate> targets)
    {
        lock (Sync)
        {
            var removed = new List<string>();
            var deleted = 0;
            var skipped = 0;
            var failed = 0;
            foreach (var candidate in targets)
            {
                var outcome = TryDeleteUnchanged(candidate.File, candidate.ExpectedLength, candidate.ExpectedMtimeUtc);
                if (outcome == DeleteOutcome.Changed)
                {
                    skipped += 1;
                    continue;
                }
                if (outcome == DeleteOutcome.Failed)
                {
                    failed += 1;
                    continue;
                }
                ForgetTracking(candidate.File);
                removed.Add(candidate.File);
                if (outcome == DeleteOutcome.Deleted) deleted += 1;
            }
            FlushArchived();
            FlushNames();
            FlushIndex(force: true);
            return (removed, deleted, skipped, failed);
        }
    }

    public static bool DeletePermanently(string file, long? expectedLength = null, DateTime? expectedMtimeUtc = null)
    {
        lock (Sync)
        {
            var outcome = TryDeleteUnchanged(file, expectedLength, expectedMtimeUtc);
            if (outcome is DeleteOutcome.Deleted or DeleteOutcome.Missing) ForgetTracking(file);
            FlushArchived();
            FlushNames();
            FlushIndex(force: true);
            if (outcome == DeleteOutcome.Changed)
                throw new IOException("会话文件在确认期间发生了变化，已中止删除。");
            if (outcome == DeleteOutcome.Failed)
                throw new IOException("删除会话文件失败，文件可能被其他程序占用。");
            return outcome == DeleteOutcome.Deleted;
        }
    }

    private static string EncodeSessionDirName(string cwd)
    {
        var trimmed = cwd.TrimEnd('\\', '/');
        var encoded = trimmed.Replace(":\\", "--", StringComparison.Ordinal)
            .Replace(":/", "--", StringComparison.Ordinal)
            .Replace('\\', '-')
            .Replace('/', '-')
            .Replace(':', '-');
        return $"--{encoded}--";
    }

    private static string? ReadHeaderCwd(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            for (var i = 0; i < 8; i++)
            {
                var line = reader.ReadLine();
                if (line is null) break;
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || !trimmed.Contains("\"session\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object
                        && Text(root, "type") == "session"
                        && Text(root, "cwd") is { Length: > 0 } cwd)
                        return cwd;
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    public static bool HasValidSessionHeader(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var firstLine = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(firstLine)) return false;
            var trimmed = firstLine.Trim();
            if (!trimmed.Contains("\"session\"", StringComparison.Ordinal)) return false;
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && Text(root, "type") == "session"
                && Text(root, "id") is { Length: > 0 };
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? ReadFirstParentId(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var firstLine = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(firstLine)) return null;
            using var doc = JsonDocument.Parse(firstLine.Trim());
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Text(doc.RootElement, "parentId") : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ReadLastEntryId(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length == 0) return null;
            var len = (int)Math.Min(TailBytes, info.Length);
            var start = info.Length - len;
            var text = ReadRange(file, start, len);
            var lines = text.Split('\n');
            var minIndex = start > 0 ? 1 : 0;
            for (var i = lines.Length - 1; i >= minIndex; i--)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && Text(doc.RootElement, "id") is { Length: > 0 } id)
                        return id;
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    /// 尝试把旧版物理移入 sessions-trash 的前半段与活目录里缺失文件头的后半段无损拼接。
    /// 仅在活文件静默 >= 60 秒、无活终端引用且拼接前后长度与时间戳完全未变时才原子替换，避免覆盖刚落盘消息。
    private static bool TryStitchSplitSession(string trashHeadFile, string activeTailFile, string trashRoot)
    {
        if (HasValidSessionHeader(activeTailFile) || !HasValidSessionHeader(trashHeadFile))
            return false;

        FileInfo tailInfo;
        try
        {
            tailInfo = new FileInfo(activeTailFile);
            if (!tailInfo.Exists) return false;
            if (DateTime.UtcNow - tailInfo.LastWriteTimeUtc < TimeSpan.FromSeconds(60))
                return false;
        }
        catch (Exception)
        {
            return false;
        }

        if (IsReferencedByLiveTermStatus(activeTailFile))
            return false;

        var headLastId = ReadLastEntryId(trashHeadFile);
        var tailParentId = ReadFirstParentId(activeTailFile);
        if (string.IsNullOrEmpty(headLastId) || !string.Equals(headLastId, tailParentId, StringComparison.Ordinal))
            return false;

        var origLen = tailInfo.Length;
        var origTimeUtc = tailInfo.LastWriteTimeUtc;
        var tmpPath = $"{activeTailFile}.{Environment.ProcessId}.stitch.tmp";
        try
        {
            using (var output = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte lastByte = 0;
                using (var head = new FileStream(trashHeadFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (head.Length > 0)
                    {
                        head.Seek(-1, SeekOrigin.End);
                        lastByte = (byte)head.ReadByte();
                        head.Seek(0, SeekOrigin.Begin);
                    }
                    head.CopyTo(output, 1024 * 1024);
                }
                if (lastByte != (byte)'\n') output.WriteByte((byte)'\n');
                using (var tail = new FileStream(activeTailFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    tail.CopyTo(output, 1024 * 1024);
                }
            }

            var recheck = new FileInfo(activeTailFile);
            if (!recheck.Exists || recheck.Length != origLen || recheck.LastWriteTimeUtc != origTimeUtc)
            {
                try { File.Delete(tmpPath); } catch { }
                return false;
            }

            File.SetLastWriteTimeUtc(tmpPath, origTimeUtc);
            File.Move(tmpPath, activeTailFile, overwrite: true);
            Cache.Remove(activeTailFile);
            _indexDirty = true;

            // 将已消费的旧前半段移入 .consumed 目录，防止用户以后永久删除该会话后重启又复活旧前半段。
            try
            {
                var consumedDir = Path.Combine(trashRoot, ".consumed");
                Directory.CreateDirectory(consumedDir);
                var consumedDest = Path.Combine(consumedDir, $"{Path.GetFileName(Path.GetDirectoryName(trashHeadFile))}_{Path.GetFileName(trashHeadFile)}");
                File.Move(trashHeadFile, consumedDest, overwrite: true);
            }
            catch (Exception)
            {
            }

            TerminalWindow.Log($"自动拼接恢复断头会话：{activeTailFile}");
            return true;
        }
        catch (Exception)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return false;
        }
    }

    private static bool IsReferencedByLiveTermStatus(string sessionFile)
    {
        try
        {
            var termsDir = Path.Combine(App.Runtime, "terms");
            if (!Directory.Exists(termsDir)) return false;
            var fullTarget = Path.GetFullPath(sessionFile);
            foreach (var path in Directory.EnumerateFiles(termsDir, "*.wt.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (root.TryGetProperty("alive", out var aliveEl) && aliveEl.ValueKind == JsonValueKind.False) continue;
                    if (Text(root, "file") is not { Length: > 0 } filePath) continue;
                    if (!string.Equals(Path.GetFullPath(filePath), fullTarget, StringComparison.OrdinalIgnoreCase)) continue;
                    if (root.TryGetProperty("pid", out var pidEl) && pidEl.ValueKind == JsonValueKind.Number && pidEl.TryGetInt32(out var pid) && pid > 0)
                    {
                        try
                        {
                            using var p = System.Diagnostics.Process.GetProcessById(pid);
                            if (!p.HasExited && string.Equals(p.ProcessName, "node", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return false;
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

    /// 把旧版物理归档到 sessions-trash 里的 .jsonl 迁回 sessions 目录并标记为软归档，
    /// 目标路径已有文件时保留原件，遇到缺失会话头的文件记录待人工核对。
    private static void MigrateLegacyTrashOnce()
    {
        if (_legacyTrashMigrated) return;
        _legacyTrashMigrated = true;

        var trashRoot = Path.Combine(AgentDir, "sessions-trash");
        if (!Directory.Exists(trashRoot)) return;

        var nowUtc = DateTime.UtcNow;
        var migrated = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(trashRoot).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var dirName = Path.GetFileName(dir);
                if (string.Equals(dirName, ".consumed", StringComparison.OrdinalIgnoreCase)
                    || dirName.StartsWith("repaired-", StringComparison.OrdinalIgnoreCase))
                    continue;
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(dir, "*.jsonl").ToList();
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var file in files)
                {
                    var cwd = ReadHeaderCwd(file);
                    if (string.IsNullOrWhiteSpace(cwd)) continue;

                    var targetDir = Path.Combine(Root, EncodeSessionDirName(cwd));
                    var dest = Path.Combine(targetDir, Path.GetFileName(file));
                    if (File.Exists(dest))
                    {
                        // 绝不在后台自动覆盖现有活文件（防止与正在追加写入的 Pi 产生 TOCTOU 丢失刚落盘消息）。
                        if (!HasValidSessionHeader(dest))
                            TerminalWindow.Log($"提示：活会话缺少 session 头，且 sessions-trash 中存在同名旧片段，请手动核对：{dest}");
                        continue;
                    }

                    try
                    {
                        var info = new FileInfo(file);
                        var baseline = info.LastWriteTimeUtc > nowUtc ? info.LastWriteTimeUtc : nowUtc;
                        Directory.CreateDirectory(targetDir);
                        File.Move(file, dest);
                        lock (ArchivedSync)
                        {
                            Archived[dest] = baseline;
                            _archivedDirty = true;
                        }
                        migrated += 1;
                    }
                    catch (Exception)
                    {
                        // 单个文件迁移失败不影响其余会话
                    }
                }

                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
                }
                catch (Exception)
                {
                }
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(trashRoot).Any())
                    Directory.Delete(trashRoot);
            }
            catch (Exception)
            {
            }
        }
        catch (Exception)
        {
        }

        if (migrated > 0)
        {
            FlushArchived();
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

    public static void Forget(string file)
    {
        lock (Sync) Cache.Remove(file);
    }

    /// 手动刷新时丢掉所有按 (大小, 修改时间) 缓存的结果，强制重读磁盘。
    public static void ClearCache()
    {
        lock (Sync) Cache.Clear();
    }

    public static string FolderName(string cwd)
    {
        var trimmed = cwd.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? cwd : name;
    }

    private static string ExtractSessionIdFromFileName(string file)
    {
        var stem = Path.GetFileNameWithoutExtension(file);
        var underscore = stem.LastIndexOf('_');
        return underscore >= 0 && underscore + 1 < stem.Length ? stem[(underscore + 1)..] : stem;
    }

    /// 当会话文件缺少首行 {"type":"session"} 头时（例如大文件被裁剪/移走后旧进程继续追加写入），
    /// 从目录名 `--D--project-shapez-MLJ_Shapez_Mods--` 还原工作区路径（优先按磁盘真实目录分段匹配）。
    private static string? ResolveFallbackCwd(string sessionFile)
    {
        var dirName = Path.GetFileName(Path.GetDirectoryName(sessionFile));
        if (string.IsNullOrEmpty(dirName) || !dirName.StartsWith("--", StringComparison.Ordinal) || !dirName.EndsWith("--", StringComparison.Ordinal))
            return null;
        var inner = dirName[2..^2];
        if (inner.Length < 3 || !char.IsLetter(inner[0]) || inner[1] != '-' || inner[2] != '-')
            return null;

        var root = $"{char.ToUpperInvariant(inner[0])}:\\";
        var rest = inner[3..];
        if (rest.Length == 0) return root;

        var tokens = rest.Split('-');
        return MatchExistingPath(root, tokens, 0) ?? Path.Combine(root, string.Join(Path.DirectorySeparatorChar, tokens));
    }

    private static string? MatchExistingPath(string currentDir, string[] tokens, int index)
    {
        if (index >= tokens.Length)
            return Directory.Exists(currentDir) ? currentDir : null;

        // 优先尝试含连字符的较长目录名（如 pi-desktop），再回退到短分段。
        for (var end = tokens.Length; end > index; end--)
        {
            var segment = string.Join("-", tokens, index, end - index);
            if (segment.Length == 0) continue;
            var candidate = Path.Combine(currentDir, segment);
            if (!Directory.Exists(candidate)) continue;
            var resolved = MatchExistingPath(candidate, tokens, end);
            if (resolved is not null) return resolved;
        }
        return null;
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

    private sealed record CachedIndexEntry(long Length, long MtimeTicks, SessionItem Item);

    private static Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)> LoadIndex()
    {
        var map = new Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(IndexPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, CachedIndexEntry>>(File.ReadAllText(IndexPath));
                if (parsed is not null)
                {
                    foreach (var (path, entry) in parsed)
                    {
                        if (entry?.Item is null) continue;
                        map[path] = (entry.Length, new DateTime(entry.MtimeTicks, DateTimeKind.Utc), entry.Item);
                    }
                }
            }
        }
        catch (Exception)
        {
            // 索引缓存损坏时重建即可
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

    private static void FlushIndex(bool force = false)
    {
        if (!_indexDirty) return;
        var now = DateTime.UtcNow;
        if (!force && now - _lastIndexFlushUtc < IndexFlushInterval) return;
        try
        {
            var dir = Path.GetDirectoryName(IndexPath)!;
            Directory.CreateDirectory(dir);
            var payload = new Dictionary<string, CachedIndexEntry>(Cache.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (path, entry) in Cache)
            {
                payload[path] = new CachedIndexEntry(entry.Length, entry.Mtime.Ticks, entry.Item);
            }
            var temp = $"{IndexPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(payload));
            File.Move(temp, IndexPath, overwrite: true);
            _indexDirty = false;
            _lastIndexFlushUtc = now;
        }
        catch (Exception)
        {
            // 保留 _indexDirty，下次重试
        }
    }

    private static Dictionary<string, string> LoadNames()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(NamesPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(NamesPath));
                if (parsed is not null)
                {
                    foreach (var pair in parsed) map[pair.Key] = pair.Value;
                }
            }
        }
        catch (Exception)
        {
            // 名字缓存损坏就重新扫
        }
        return map;
    }

    private static void RememberName(string file, string name)
    {
        if (string.IsNullOrEmpty(name)) return;
        if (Names.TryGetValue(file, out var existing) && existing == name) return;
        Names[file] = name;
        _namesDirty = true;
    }

    private static void FlushNames()
    {
        if (!_namesDirty) return;
        try
        {
            var dir = Path.GetDirectoryName(NamesPath)!;
            Directory.CreateDirectory(dir);
            var temp = $"{NamesPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Names));
            File.Move(temp, NamesPath, overwrite: true);
            _namesDirty = false;
        }
        catch (Exception)
        {
            // 保留 _namesDirty，下次重试
        }
    }

    private static SessionItem? Describe(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists) return null;

        if (Cache.TryGetValue(file, out var cached))
        {
            if (cached.Length == info.Length && cached.Mtime == info.LastWriteTimeUtc)
            {
                return cached.Item;
            }
            if (info.Length > cached.Length && !string.IsNullOrEmpty(cached.Item.Detail))
            {
                var (updatedCached, consumedLength) = DescribeAppended(file, info, cached.Length, cached.Item);
                if (consumedLength != cached.Length || !Equals(updatedCached, cached.Item))
                {
                    Cache[file] = (consumedLength, info.LastWriteTimeUtc, updatedCached);
                    _indexDirty = true;
                }
                return updatedCached;
            }
        }

        var headLen = (int)Math.Min(HeadBytes, info.Length);
        var (header, first, headName, headText) = ReadHeadSummary(file, headLen);
        if (first.Length == 0 && info.Length > headLen)
        {
            // 少数会话首行或系统消息超过 16KB 时，仅针对该文件补读到 64KB。
            headLen = (int)Math.Min(HeadFallbackBytes, info.Length);
            (header, first, headName, headText) = ReadHeadSummary(file, headLen);
        }
        var cwd = header?.Cwd is { Length: > 0 } headerCwd ? headerCwd : ResolveFallbackCwd(file);
        if (string.IsNullOrEmpty(cwd)) return null;

        string name;
        string lastMessageAt;
        string lastTimestamp;
        string lastUserText;
        if (info.Length > headLen)
        {
            (name, lastMessageAt, lastTimestamp, lastUserText) = ReadTailSummary(file, info.Length);
        }
        else
        {
            // 小文件已完整读入 headText，直接倒扫尾部提取最新 session_info 和最后消息时间，无需二次磁盘读取。
            (name, lastMessageAt, lastTimestamp, lastUserText) = ParseTailSummaryText(headText, dropFirstLine: false);
        }

        // 绝不做几十 MB 的文件正文回扫：仅依次检查尾部窗口 → 本地名字缓存 → 文件头。
        var stampPrefix = info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|";
        if (name.Length > 0)
        {
            RememberName(file, stampPrefix + name);
        }
        else if (Names.TryGetValue(file, out var cachedEntry))
        {
            var sep = cachedEntry.IndexOf('|');
            var cachedName = sep > 0 ? cachedEntry[(sep + 1)..] : cachedEntry;
            if (cachedName.Length > 0) name = cachedName;
        }

        if (name.Length == 0 && headName.Length > 0)
            name = headName;

        if (first.Length == 0) first = lastUserText;
        var label = NameSuffix.Replace(name, "").Trim();
        // Pi 自己起的名字就是首句截断，跟下面的首句重复，这种就留空只显示首句。
        var stem = Ellipsis.Replace(label, "").Trim();
        var displayName = stem.Length > 0 && first.StartsWith(stem, StringComparison.Ordinal) ? "" : label;

        var activeStamp = lastMessageAt.Length > 0 ? lastMessageAt : lastTimestamp;
        var updated = DateTime.TryParse(activeStamp, out var stampTime)
            ? stampTime.ToLocalTime()
            : info.LastWriteTime;

        var caption = label.Length > 0 ? label : first.Length > 0 ? Truncate(first, 48) : Path.GetFileNameWithoutExtension(file);
        var item = new SessionItem
        {
            File = file,
            Id = header?.Id ?? ExtractSessionIdFromFileName(file),
            Cwd = cwd,
            Title = displayName,
            Detail = Truncate(first, 200),
            Caption = caption,
            UpdatedAt = updated,
        };
        Cache[file] = (info.Length, info.LastWriteTimeUtc, item);
        _indexDirty = true;
        return item;
    }

    private static (SessionItem Item, long ConsumedLength) DescribeAppended(string file, FileInfo info, long cachedLength, SessionItem cachedItem)
    {
        var deltaStart = Math.Max(cachedLength, info.Length - 65536);
        var (rawBytes, byteBefore) = ReadBytesWithPrev(file, deltaStart, (int)(info.Length - deltaStart));
        var lastLf = Array.LastIndexOf(rawBytes, (byte)'\n');
        var consumedLength = lastLf >= 0 ? deltaStart + lastLf + 1 : cachedLength;
        var decodeLen = lastLf >= 0 ? lastLf + 1 : rawBytes.Length;
        var text = Encoding.UTF8.GetString(rawBytes, 0, decodeLen);
        var lines = text.Split('\n');
        var scanForInfo = text.Contains("\"session_info\"", StringComparison.Ordinal);
        var minIndex = deltaStart > 0 && byteBefore != (byte)'\n' ? 1 : 0;

        var lastMessageAt = "";
        var lastTimestamp = "";
        var foundName = "";
        var hasSessionInfo = false;

        for (var index = lines.Length - 1; index >= minIndex; index -= 1)
        {
            var trimmed = lines[index].Trim();
            if (trimmed.Length == 0) continue;
            var maybeInfo = scanForInfo && trimmed.Contains("\"session_info\"", StringComparison.Ordinal);
            var maybeTimestamp = trimmed.Contains("\"timestamp\"", StringComparison.Ordinal);
            if (!maybeInfo && !maybeTimestamp) continue;

            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = Text(root, "type") ?? "";
                if (maybeTimestamp && lastMessageAt.Length == 0 && Text(root, "timestamp") is { Length: > 0 } stamp)
                {
                    if (lastTimestamp.Length == 0) lastTimestamp = stamp;
                    if (type == "message") lastMessageAt = stamp;
                }
                if (maybeInfo && !hasSessionInfo && type == "session_info" && Text(root, "name") is { Length: > 0 } nameWritten)
                {
                    hasSessionInfo = true;
                    foundName = nameWritten;
                }
                if (lastMessageAt.Length > 0 && (!scanForInfo || hasSessionInfo)) break;
            }
            catch (JsonException)
            {
                // 半条记录或未写完的行，跳过
            }
        }

        // 只在检测到真实 message 时间戳时推进 UpdatedAt（避免单独写 session_info 误触发自动解归档）。
        var activeStamp = lastMessageAt.Length > 0 ? lastMessageAt : "";
        var updated = activeStamp.Length > 0 && DateTime.TryParse(activeStamp, out var stampTime)
            ? stampTime.ToLocalTime()
            : cachedItem.UpdatedAt;

        var displayName = cachedItem.Title;
        var caption = cachedItem.Caption;
        if (hasSessionInfo)
        {
            var label = NameSuffix.Replace(foundName, "").Trim();
            var stem = Ellipsis.Replace(label, "").Trim();
            displayName = stem.Length > 0 && cachedItem.Detail.StartsWith(stem, StringComparison.Ordinal) ? "" : label;
            if (label.Length > 0) caption = label;
            var stampPrefix = info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|";
            RememberName(file, stampPrefix + foundName);
        }

        var item = new SessionItem
        {
            File = cachedItem.File,
            Id = cachedItem.Id,
            Cwd = cachedItem.Cwd,
            Title = displayName,
            Detail = cachedItem.Detail,
            Caption = caption,
            UpdatedAt = updated,
        };
        return (item, consumedLength);
    }

    private static (byte[] Data, int ByteBefore) ReadBytesWithPrev(string file, long start, int length)
    {
        if (length <= 0) return (Array.Empty<byte>(), -1);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
        var byteBefore = -1;
        if (start > 0)
        {
            stream.Seek(start - 1, SeekOrigin.Begin);
            byteBefore = stream.ReadByte();
        }
        else
        {
            stream.Seek(0, SeekOrigin.Begin);
        }
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = stream.Read(buffer, read, length - read);
            if (count <= 0) break;
            read += count;
        }
        if (read < length) Array.Resize(ref buffer, read);
        return (buffer, byteBefore);
    }

    /// 快速扫头部：拿到 session 头、首条用户消息和头部名字就提前停止，不解析其余无关 JSON 行。
    private static (Record? Header, string FirstUser, string HeadName, string RawText) ReadHeadSummary(string file, int length)
    {
        var text = ReadRange(file, 0, length);
        var lines = text.Split('\n');
        Record? header = null;
        var firstUser = "";
        var headName = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var wantSession = header is null && line.Contains("\"session\"", StringComparison.Ordinal);
            var wantInfo = headName.Length == 0 && line.Contains("\"session_info\"", StringComparison.Ordinal);
            var wantUser = firstUser.Length == 0 && line.Contains("\"user\"", StringComparison.Ordinal);
            if (!wantSession && !wantInfo && !wantUser) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = Read(doc.RootElement);
                if (header is null && rec.Type == "session") header = rec;
                else if (headName.Length == 0 && rec.Type == "session_info" && rec.Name is { Length: > 0 } n) headName = n;
                else if (firstUser.Length == 0 && rec.Type == "message" && rec.Role == "user" && rec.Text is { Length: > 0 } t) firstUser = t;
                if (header is not null && firstUser.Length > 0 && headName.Length > 0) break;
            }
            catch (JsonException)
            {
                // 半条或写坏的行，跳过
            }
        }
        return (header, firstUser, headName, text);
    }

    /// 单次固定上限倒扫尾部：只解析最后几条含 timestamp / session_info 的行，拿到即停。
    private static (string Name, string LastMessageAt, string LastTimestamp, string LastUserText) ReadTailSummary(string file, long size)
    {
        var length = (int)Math.Min(TailBytes, size);
        var start = size - length;
        var text = ReadRange(file, start, length);
        return ParseTailSummaryText(text, dropFirstLine: start > 0);
    }

    private static (string Name, string LastMessageAt, string LastTimestamp, string LastUserText) ParseTailSummaryText(string text, bool dropFirstLine)
    {
        var lines = text.Split('\n');
        var minIndex = dropFirstLine ? 1 : 0;
        var hasInfoToken = text.Contains("\"session_info\"", StringComparison.Ordinal);

        var name = "";
        var lastMessageAt = "";
        var lastTimestamp = "";
        var lastUserText = "";
        for (var index = lines.Length - 1; index >= minIndex; index -= 1)
        {
            var line = lines[index].Trim();
            if (line.Length == 0) continue;
            var wantInfo = hasInfoToken && name.Length == 0 && line.Contains("\"session_info\"", StringComparison.Ordinal);
            var wantStamp = lastMessageAt.Length == 0 && line.Contains("\"timestamp\"", StringComparison.Ordinal);
            if (!wantInfo && !wantStamp) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = Read(doc.RootElement);
                if (lastTimestamp.Length == 0 && rec.Timestamp is { Length: > 0 } anyStamp) lastTimestamp = anyStamp;
                if (lastMessageAt.Length == 0 && rec.Type == "message" && rec.Timestamp is { Length: > 0 } stamp) lastMessageAt = stamp;
                if (lastUserText.Length == 0 && rec.Type == "message" && rec.Role == "user" && rec.Text is { Length: > 0 } uText) lastUserText = uText;
                if (name.Length == 0 && rec.Type == "session_info" && rec.Name is { Length: > 0 } written) name = written;
                if (lastMessageAt.Length > 0 && (!hasInfoToken || name.Length > 0)) break;
            }
            catch (JsonException)
            {
                // 半条或写坏的行，跳过
            }
        }
        return (name, lastMessageAt, lastTimestamp, lastUserText);
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length] + "…";

    private static string FirstUserText(List<Record> records)
    {
        foreach (var record in records)
        {
            if (record.Type == "message" && record.Role == "user" && record.Text is { Length: > 0 } text) return text;
        }
        return "";
    }

    private static string ReadRange(string file, long start, int length)
    {
        if (length <= 0) return "";
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = stream.Read(buffer, read, length - read);
            if (count <= 0) break;
            read += count;
        }
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// 按行解析；从文件中间读起来的第一行可能是半条记录，丢掉。
    private static List<Record> Parse(string text, bool dropFirstLine)
    {
        var records = new List<Record>();
        var lines = text.Split('\n');
        for (var index = dropFirstLine ? 1 : 0; index < lines.Length; index += 1)
        {
            var line = lines[index].Trim();
            if (line.Length == 0) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                records.Add(Read(document.RootElement));
            }
            catch (JsonException)
            {
                // 半条记录或写坏的记录，跳过
            }
        }
        return records;
    }

    private static Record Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return new Record("", null, null, null, null, null, null);
        var type = Text(root, "type") ?? "";
        string? role = null;
        string? message = null;
        if (root.TryGetProperty("message", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            role = Text(body, "role");
            message = role == "user" ? UserText(body) : null;
        }
        return new Record(type, Text(root, "timestamp"), Text(root, "name"), role, message, Text(root, "cwd"), Text(root, "id"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string RecentConversation(string file)
    {
        var size = new FileInfo(file).Length;
        var length = (int)Math.Min(4 * 1024 * 1024, size);
        var tail = ReadRange(file, size - length, length);
        var entries = new Stack<string>();
        var chars = 0;
        foreach (var line in tail.Split('\n').Reverse())
        {
            if (entries.Count >= 100 || chars >= 100_000) break;
            if (!line.Contains("\"message\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || Text(root, "type") != "message"
                    || !root.TryGetProperty("message", out var body) || body.ValueKind != JsonValueKind.Object) continue;
                var role = Text(body, "role");
                if (role is not ("user" or "assistant") || MessageText(body) is not { Length: > 0 } text) continue;
                if (text.Length > 100_000 - chars) text = "…" + text[^(100_000 - chars)..];
                entries.Push((role == "user" ? "你" : "Pi") + "\n" + text.Trim());
                chars += text.Length;
            }
            catch (JsonException) { } // 末行可能还没写完，首行可能只读到后半段。
        }
        return entries.Count == 0 ? "最近的会话记录中还没有可显示的文字。" : string.Join("\n\n", entries);
    }

    private static string? MessageText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        string raw;
        if (content.ValueKind == JsonValueKind.String)
        {
            raw = content.GetString() ?? "";
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && Text(part, "type") == "text" && Text(part, "text") is { } text)
                {
                    parts.Add(text);
                }
            }
            raw = string.Join(" ", parts);
        }
        else
        {
            return null;
        }

        return raw;
    }

    private static string? UserText(JsonElement message)
    {
        if (MessageText(message) is not { } raw) return null;
        var stripped = Spaces.Replace(Tags.Replace(raw, " "), " ").Trim();
        return stripped.Length == 0 ? null : stripped;
    }

    private sealed record Record(string Type, string? Timestamp, string? Name, string? Role, string? Text, string? Cwd, string? Id);
}
