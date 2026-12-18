using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PiDesk;

public static partial class Sessions
{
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
        var changed = Cache.Remove(file);
        if (_snapshot is not null && _snapshot.Remove(file, out var deleted))
        {
            var group = ByWorkspace[deleted.Cwd];
            group.Remove(deleted);
            if (group.Count == 0) ByWorkspace.Remove(deleted.Cwd);
            changed = true;
        }
        lock (ArchivedSync)
        {
            if (Archived.Remove(file)) _archivedDirty = true;
        }
        lock (McpCreatedSync)
        {
            if (McpCreated.Remove(file)) _mcpCreatedDirty = true;
        }
        if (Names.Remove(file)) _namesDirty = true;
        if (changed) BumpDataVersion();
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
}
