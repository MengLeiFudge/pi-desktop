using System.IO;
using System.Windows.Threading;

namespace PiDesk;

public partial class MainWindow
{
    private long _loadedVersion;

    private static Task<List<WorkspaceItem>> LoadSessionsAsync() => Task.Run(() =>
    {
        var prev = Thread.CurrentThread.Priority;
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            return Sessions.Load();
        }
        finally
        {
            Thread.CurrentThread.Priority = prev;
        }
    });

    private static Task<List<WorkspaceItem>?> LoadChangedSessionsAsync(string[] relativePaths) => Task.Run(() =>
    {
        var prev = Thread.CurrentThread.Priority;
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            return Sessions.LoadChanged(relativePaths);
        }
        finally
        {
            Thread.CurrentThread.Priority = prev;
        }
    });

    private void EnsureSessionsWatcher()
    {
        if (_sessionsWatcher is not null) return;
        // 创建失败后退避重试，期间由快速轮询兜底，避免每个 tick 反复创建失败。
        if (DateTime.UtcNow < _watcherRetryAtUtc) return;
        TryStartSessionsWatcher();
    }

    private void TryStartSessionsWatcher()
    {
        if (_sessionsWatcher is not null) return;
        var root = Sessions.Root;
        if (!Directory.Exists(root))
        {
            ApplyPollingInterval();
            return;
        }
        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            FileSystemEventHandler onChanged = (_, e) => RecordWatcherChange(e.ChangeType, e.Name);
            // 原子写入以临时文件改名为 .jsonl 落盘；改名无法局部确认，交给全量扫描。
            RenamedEventHandler onRenamed = (_, e) =>
            {
                if (Sessions.AffectsScan(e.ChangeType, e.Name) || Sessions.AffectsScan(e.ChangeType, e.OldName))
                    RecordWatcherChange(WatcherChangeTypes.Renamed, null);
            };
            watcher.Created += onChanged;
            watcher.Changed += onChanged;
            watcher.Deleted += onChanged;
            watcher.Renamed += onRenamed;
            watcher.Error += (_, error) => OnSessionsWatcherError(watcher, error);
            watcher.EnableRaisingEvents = true;
            _sessionsWatcher = watcher;
            _watcherCreateFailures = 0;
            _watcherRetryAtUtc = DateTime.MinValue;
        }
        catch (Exception error)
        {
            ScheduleWatcherRetry();
            TerminalWindow.Log($"启动会话目录监听失败，改用轮询兜底：{error.Message}");
        }
        ApplyPollingInterval();
    }

    private void OnSessionsWatcherError(FileSystemWatcher watcher, ErrorEventArgs error)
    {
        // 缓冲区溢出等错误会让 watcher 停上报，必须丢弃旧监听并立即全量重扫。
        TerminalWindow.Log($"会话目录监听中断，重建监听后重扫：{error.GetException().Message}");
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_closed || !ReferenceEquals(watcher, _sessionsWatcher)) return;
            DisposeSessionsWatcher();
            lock (_pendingChangesSync)
            {
                _pendingFullScan = 1;
                _pendingChangedPaths.Clear();
            }
            _nextSessionScanAtUtc = DateTime.MinValue;
            _watcherRetryAtUtc = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            ApplyPollingInterval();
            OnPollTick();
        }));
    }

    private void ScheduleWatcherRetry()
    {
        _watcherCreateFailures += 1;
        _watcherRetryAtUtc = DateTime.UtcNow
            + TimeSpan.FromSeconds(Math.Min(WatcherRetryMaxDelay.TotalSeconds, 5 * _watcherCreateFailures));
    }

    /// watcher 在线时把会话目录扫描降为低频兜底，watcher 不可用时恢复 4 秒扫描。终端同步不受影响，始终每 4 秒。
    private void ApplyPollingInterval()
    {
        _sessionScanInterval = _sessionsWatcher is not null ? IdleSessionScanInterval : TerminalSyncInterval;
    }

    /// 磁盘快照已变：作废正在进行的后台扫描结果，并让下一次轮询立即全量重扫。
    private void InvalidateSessionScan()
    {
        _loadGeneration++;
        lock (_pendingChangesSync)
        {
            _pendingFullScan = 1;
            _pendingChangedPaths.Clear();
        }
        _nextSessionScanAtUtc = DateTime.MinValue;
    }

    /// watcher 回调只记录变化路径；文件单点变化走增量刷新，删除、改名、目录变化和读取失败回退全量扫描。
    private void RecordWatcherChange(WatcherChangeTypes change, string? relativePath)
    {
        if (!Sessions.AffectsScan(change, relativePath)) return;
        var incremental = (change is WatcherChangeTypes.Created or WatcherChangeTypes.Changed)
            && Sessions.IsIncrementalPath(relativePath);
        lock (_pendingChangesSync)
        {
            if (!incremental)
            {
                _pendingFullScan = 1;
                _pendingChangedPaths.Clear();
            }
            else if (_pendingFullScan == 0)
            {
                _pendingChangedPaths.Add(relativePath!);
            }
        }
        ScheduleWatchRefresh();
    }

    private bool HasPendingWatcherWork()
    {
        lock (_pendingChangesSync) return _pendingFullScan != 0 || _pendingChangedPaths.Count > 0;
    }

    private bool TryTakeScanRequest(bool fullDue, out bool fullScan, out string[] changedPaths)
    {
        lock (_pendingChangesSync)
        {
            fullScan = fullDue || _pendingFullScan != 0;
            if (fullScan)
            {
                _pendingFullScan = 0;
                _pendingChangedPaths.Clear();
                changedPaths = Array.Empty<string>();
            }
            else if (_pendingChangedPaths.Count > 0)
            {
                changedPaths = _pendingChangedPaths.ToArray();
                _pendingChangedPaths.Clear();
            }
            else
            {
                changedPaths = Array.Empty<string>();
            }
        }
        return fullScan || changedPaths.Length > 0;
    }

    private void ScheduleWatchRefresh()
    {
        // watcher 回调在多个工作线程并发到达，用 Interlocked 保证只排一次重绘回调。
        if (Interlocked.Exchange(ref _watchRefreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Volatile.Write(ref _watchRefreshQueued, 0);
            if (_closed) return;
            if (!_watchDebounce.IsEnabled) _watchDebounce.Start();
        }));
    }

    private void DisposeSessionsWatcher()
    {
        if (_sessionsWatcher is null) return;
        try
        {
            _sessionsWatcher.EnableRaisingEvents = false;
            _sessionsWatcher.Dispose();
        }
        catch
        {
            // Ignore watcher dispose failure.
        }
        _sessionsWatcher = null;
        ApplyPollingInterval();
    }

    private async void OnPollTick()
    {
        if (_closed) return;
        EnsureSessionsWatcher();
        if (_isDragging) return;
        if (!HasPendingWatcherWork() && DateTime.UtcNow < _nextSessionScanAtUtc)
        {
            SyncTerminals(forceExternalScan: false);
            if (_lastTerminalSignature != TerminalSignature())
            {
                ClearExitedSelection();
                EnsureWorkOrder();
                RenderCurrent();
            }
            return;
        }
        if (_loadingSessions)
        {
            _pollAgain = true;
            return;
        }
        _loadingSessions = true;
        try
        {
            do
            {
                _pollAgain = false;
                var generation = _loadGeneration;
                var fullDue = DateTime.UtcNow >= _nextSessionScanAtUtc;
                if (!TryTakeScanRequest(fullDue, out var fullScan, out var changedPaths)) break;
                List<WorkspaceItem> loaded;
                try
                {
                    if (fullScan)
                    {
                        _nextSessionScanAtUtc = DateTime.UtcNow + _sessionScanInterval;
                        loaded = await LoadSessionsAsync();
                    }
                    else
                    {
                        var incremental = await LoadChangedSessionsAsync(changedPaths);
                        if (incremental is not null)
                        {
                            loaded = incremental;
                        }
                        else
                        {
                            // 删除、改名、目录变化或读取失败等无法局部确认的情况回退全量扫描。
                            _nextSessionScanAtUtc = DateTime.UtcNow + _sessionScanInterval;
                            loaded = await LoadSessionsAsync();
                        }
                    }
                }
                catch (Exception error)
                {
                    _nextSessionScanAtUtc = DateTime.MinValue;
                    TerminalWindow.Log($"后台扫描会话失败，保留上次快照：{error.Message}");
                    break;
                }
                if (_closed) return;
                if (_isDragging) { _nextSessionScanAtUtc = DateTime.MinValue; return; }
                if (generation != _loadGeneration)
                {
                    // 扫描期间用户删了会话或手动刷新过，丢掉这份旧快照重新扫描。
                    _pollAgain = true;
                    continue;
                }
                _loaded = loaded;
                _hasFullSessionScan = true;
                SyncTerminals(forceExternalScan: false);

                var stateShifted = ClearExitedSelection();
                EnsureWorkOrder();
                var signature = Signature();
                if (stateShifted || _loadedVersion != signature.DataVersion || signature != _signature)
                {
                    _loadedVersion = signature.DataVersion;
                    _signature = signature;
                    Render();
                }
                UpdateTimes();
            } while (_pollAgain && !_isDragging);
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"轮询刷新异常：{error.Message}");
        }
        finally
        {
            _loadingSessions = false;
        }
    }

    private bool ClearExitedSelection()
    {
        if (_activeKey is null || Terminal.IsOpen(_activeKey) || Terminal.IsStarting(_activeKey)) return false;
        _activeKey = null;
        _activeFile = null;
        ShowHint("进程已退出。点左侧会话可重新打开。");
        SetHeader("未打开会话", "");
        return true;
    }

    private void RefreshUi(bool force = false, bool scheduleDiskReload = false)
    {
        if (_isDragging) return;
        SyncTerminals(forceExternalScan: false);
        EnsureWorkOrder();
        var signature = Signature();
        if (force || signature != _signature)
        {
            _signature = signature;
            Render();
        }
        UpdateTimes();
        if (scheduleDiskReload)
        {
            InvalidateSessionScan();
            OnPollTick();
        }
    }

    private bool SyncTerminals(bool forceExternalScan = true)
    {
        if (!ReferenceEquals(_indexedWorkspaces, _loaded))
        {
            _loadedFiles = _loaded.SelectMany(w => w.Sessions).Select(s => s.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _indexedWorkspaces = _loaded;
        }
        return Terminal.SyncWindows(_loadedFiles, forceExternalScan);
    }
}
