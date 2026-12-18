using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace PiDesk;

public partial class MainWindow
{
    private void EnsureWorkOrder()
    {
        // 未手工拖拽排序前保持按最近活跃时间动态排序；且仅在完整扫描完成后再协调手工顺序，避免恢复期丢失隐藏工作区顺序。
        if (!_hasCustomWorkOrder || !_hasFullSessionScan) return;

        var allCwds = _loaded.Select(w => w.Cwd)
            .Concat(Terminal.PendingTerminals().Where(p => p.Kind == TerminalKind.Session).Select(p => p.Cwd))
            .Concat(Terminal.AllExternalTerms().Select(e => e.Cwd).Where(c => !string.IsNullOrWhiteSpace(c)).Cast<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var known = new HashSet<string>(_workOrder, StringComparer.OrdinalIgnoreCase);
        var fresh = allCwds.Where(cwd => !known.Contains(cwd)).ToList();
        if (fresh.Count > 0)
        {
            var alive = new HashSet<string>(allCwds, StringComparer.OrdinalIgnoreCase);
            _workOrder = fresh.Concat(_workOrder.Where(cwd => alive.Contains(cwd))).ToList();
        }
    }

    private List<WorkspaceItem> OrderedWorkspaces()
    {
        var byCwd = new Dictionary<string, WorkspaceItem>(StringComparer.OrdinalIgnoreCase);
        var loadedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in _loaded)
        {
            var copy = new WorkspaceItem { Cwd = w.Cwd, Name = w.Name };
            copy.Sessions.AddRange(w.Sessions);
            byCwd[w.Cwd] = copy;
            foreach (var s in w.Sessions) loadedFiles.Add(s.File);
        }
        foreach (var pending in Terminal.PendingTerminals().Where(p => p.Kind == TerminalKind.Session))
        {
            if (!byCwd.ContainsKey(pending.Cwd))
            {
                byCwd[pending.Cwd] = new WorkspaceItem { Cwd = pending.Cwd, Name = Sessions.FolderName(pending.Cwd) };
            }
        }
        foreach (var ext in Terminal.AllExternalTerms())
        {
            if (loadedFiles.Contains(ext.File) || string.IsNullOrWhiteSpace(ext.Cwd)) continue;
            loadedFiles.Add(ext.File);
            if (!byCwd.TryGetValue(ext.Cwd, out var ws))
            {
                ws = new WorkspaceItem { Cwd = ext.Cwd, Name = Sessions.FolderName(ext.Cwd) };
                byCwd[ext.Cwd] = ws;
            }
            var caption = !string.IsNullOrWhiteSpace(ext.SessionName)
                ? ext.SessionName!
                : Path.GetFileNameWithoutExtension(ext.File);
            ws.Sessions.Add(new SessionItem
            {
                File = ext.File,
                Id = ext.SessionId ?? Path.GetFileNameWithoutExtension(ext.File),
                Cwd = ext.Cwd,
                Title = ext.SessionName ?? "",
                Detail = "",
                Caption = caption,
                UpdatedAt = ext.WorkingSince ?? DateTime.Now,
            });
        }

        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _workOrder.Count; i++) rank[_workOrder[i]] = i;

        return byCwd.Values
            .OrderBy(w => rank.TryGetValue(w.Cwd, out var r) ? r : int.MaxValue)
            .ThenByDescending(w => w.Sessions.Count > 0 ? w.Sessions[0].UpdatedAt : DateTime.MinValue)
            .ThenBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private void RenderCurrent()
    {
        if (_isDragging) return;
        _signature = Signature();
        Render();
        UpdateTimes();
    }

    private readonly record struct UiSignature(
        string FilterText,
        string ActiveCwd,
        string ActiveKey,
        string ActiveFile,
        bool ShowArchived,
        int ArchivedLimit,
        int WorkspacePageLimit,
        int SearchLimit,
        int WorkOrderHash,
        int CollapsedHash,
        int LimitsHash,
        long DataVersion,
        string Terminal);

    private UiSignature Signature()
    {
        var workOrder = new HashCode();
        foreach (var cwd in _workOrder) workOrder.Add(cwd);
        var collapsed = new HashCode();
        foreach (var cwd in (_showArchived ? CollapsedArchiveWorkspaces : _collapsed))
            collapsed.Add(cwd);
        var limits = new HashCode();
        foreach (var pair in _workspaceLimits) limits.Add(pair);
        var terminal = TerminalSignature();
        _lastTerminalSignature = terminal;
        return new UiSignature(
            Filter.Text,
            _activeCwd ?? "",
            _activeKey ?? "",
            _activeFile ?? "",
            _showArchived,
            _archivedLimit,
            _workspacePageLimit,
            _searchLimit,
            workOrder.ToHashCode(),
            collapsed.ToHashCode(),
            limits.ToHashCode(),
            Sessions.DataVersion,
            terminal);
    }

    private string TerminalSignature()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var key in Terminal.OpenKeys())
        {
            var sinceTicks = Terminal.WorkingSince(key)?.Ticks ?? 0;
            sb.Append("t:").Append(key).Append(':').Append(Terminal.IsStarting(key) ? '1' : '0')
              .Append(':').Append(Terminal.IsOpen(key) ? '1' : '0').Append(':').Append(sinceTicks).Append('\n');
        }
        foreach (var ext in Terminal.ExternalSignatureParts()) sb.Append(ext).Append('\n');
        return sb.ToString();
    }

    private void Render()
    {
        var query = Filter.Text.Trim();
        var temporary = Terminal.PendingTerminals();
        var pendings = temporary.Where(item => item.Kind == TerminalKind.Session).ToList();
        var utilityVms = new List<SessionVm>();
        foreach (var item in temporary)
        {
            if (item.Kind != TerminalKind.Session) utilityVms.Add(ToPendingVm(item));
        }
        // 工具终端集合变化时才重设 ItemsSource；状态变化已由 INotifyPropertyChanged 就地更新。
        var utilityKeys = utilityVms.Select(vm => vm.Key).ToList();
        if (!utilityKeys.SequenceEqual(_lastUtilityKeys, StringComparer.OrdinalIgnoreCase))
        {
            TerminalList.ItemsSource = utilityVms;
            _lastUtilityKeys = utilityKeys;
        }
        var orderedWorkspaces = OrderedWorkspaces();
        var archivedSet = Sessions.SnapshotArchived();
        var displayIds = ShortIds(orderedWorkspaces);
        var archivedTotal = orderedWorkspaces.SelectMany(w => w.Sessions).Count(s => archivedSet.Contains(s.File));
        ArchivedToggleText.Text = archivedTotal > 0 ? $"已归档 {archivedTotal}" : "已归档";
        WorkspaceSectionTitle.Text = _showArchived ? "已归档" : "工作区";
        ShowArchivedToggle.IsChecked = _showArchived;

        var rows = new List<object>();
        var workspaceCount = 0;
        WorkspaceRowVm? firstWorkspaceRow = null;
        var visibleVmKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visibleWorkspaceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remainingArchived = 0;
        var shownArchived = 0;

        foreach (var item in temporary.Where(item => item.Kind != TerminalKind.Session))
            visibleVmKeys.Add(item.Key);

        var mutatedSignatureState = false;
        if (_showArchived)
        {
            var matched = new List<(WorkspaceItem Workspace, SessionItem Session)>();
            foreach (var workspace in orderedWorkspaces)
            {
                var wsMatch = query.Length == 0
                    || workspace.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || workspace.Cwd.Contains(query, StringComparison.OrdinalIgnoreCase);

                foreach (var session in workspace.Sessions)
                {
                    if (string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase))
                        TitleText.Text = session.Caption;
                    if (!archivedSet.Contains(session.File)) continue;
                    if (!wsMatch && !Matches(session, query)) continue;
                    matched.Add((workspace, session));
                }
            }

            matched.Sort((a, b) => b.Session.UpdatedAt.CompareTo(a.Session.UpdatedAt));
            var fullCountsByCwd = matched
                .GroupBy(x => x.Workspace.Cwd, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => (
                        Run: g.Count(x => Terminal.IsWorking(x.Session.File)),
                        Open: g.Count(x => Terminal.IsOpen(x.Session.File) || Terminal.IsStarting(x.Session.File) || Terminal.HasExternalLive(x.Session.File))),
                    StringComparer.OrdinalIgnoreCase);
            remainingArchived = Math.Max(0, matched.Count - _archivedLimit);
            var page = matched.Take(_archivedLimit).ToList();
            shownArchived = page.Count;

            foreach (var group in page.GroupBy(x => x.Workspace.Cwd, StringComparer.OrdinalIgnoreCase))
            {
                var ws = group.First().Workspace;
                var counts = fullCountsByCwd.GetValueOrDefault(ws.Cwd);
                visibleWorkspaceKeys.Add(ws.Cwd);
                var expanded = !CollapsedArchiveWorkspaces.Contains(ws.Cwd);
                rows.Add(GetOrUpdateWorkspaceRow(ws.Cwd, ws.Name, expanded ? ChevronExpanded : ChevronCollapsed,
                    counts.Run, counts.Open, active: false, expanded: expanded));
                workspaceCount += 1;
                if (!expanded) continue;
                foreach (var entry in group)
                {
                    visibleVmKeys.Add(entry.Session.File);
                    rows.Add(ToVm(entry.Session, displayIds));
                }
            }

            if (remainingArchived > 0)
            {
                rows.Add(new LoadMoreRowVm
                {
                    IsArchived = true,
                    Label = $"加载更多已归档（已加载 {shownArchived} / {shownArchived + remainingArchived}）",
                });
            }
        }
        else
        {
            if (_hasFullSessionScan && !_initialCollapseApplied && query.Length == 0 && orderedWorkspaces.Count > 0)
            {
                _initialCollapseApplied = true;
                var totalUnarchived = orderedWorkspaces.Sum(w => w.Sessions.Count(s => !archivedSet.Contains(s.File)));
                if (_collapsed.Count == 0 && (totalUnarchived > 80 || orderedWorkspaces.Count > 20) && orderedWorkspaces.Count > 5)
                {
                    var keepOpen = orderedWorkspaces
                        .OrderByDescending(w => w.Sessions.Any(s => Terminal.IsOpen(s.File) || Terminal.IsStarting(s.File) || Terminal.HasExternalLive(s.File)) ? 1 : 0)
                        .ThenByDescending(w => w.Sessions.Count > 0 ? w.Sessions.Max(s => s.UpdatedAt) : DateTime.MinValue)
                        .Take(5)
                        .Select(w => w.Cwd)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var w in orderedWorkspaces)
                    {
                        if (!keepOpen.Contains(w.Cwd) && _collapsed.Add(w.Cwd))
                            mutatedSignatureState = true;
                    }
                }
            }
            if (_activeCwd is null && _activeKey is null && query.Length == 0 && orderedWorkspaces.Count > 0)
            {
                var firstWithContent = orderedWorkspaces.FirstOrDefault(w =>
                    w.Sessions.Any(s => !archivedSet.Contains(s.File))
                    || pendings.Any(p => string.Equals(p.Cwd, w.Cwd, StringComparison.OrdinalIgnoreCase)));
                if (firstWithContent is not null)
                {
                    _activeCwd = firstWithContent.Cwd;
                    mutatedSignatureState = true;
                }
            }
            var searchBudget = query.Length > 0 ? _searchLimit : int.MaxValue;
            var hiddenSearchMatches = 0;
            var hiddenWorkspaceCount = 0;
            var nonLiveWorkspacesShown = 0;
            foreach (var workspace in orderedWorkspaces)
            {
                var wsMatch = query.Length == 0
                    || workspace.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || workspace.Cwd.Contains(query, StringComparison.OrdinalIgnoreCase);

                var wsPendings = pendings
                    .Where(p => string.Equals(p.Cwd, workspace.Cwd, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var matchedPendings = wsMatch ? wsPendings : new List<PendingTerminalInfo>();

                var viewSessions = workspace.Sessions
                    .Where(s => !archivedSet.Contains(s.File))
                    .OrderBy(SessionRank)
                    .ThenByDescending(s => s.UpdatedAt)
                    .ToList();

                foreach (var session in workspace.Sessions)
                {
                    if (string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase))
                        TitleText.Text = session.Caption;
                }

                var matchedSessions = new List<SessionItem>();
                foreach (var session in viewSessions)
                {
                    if (!wsMatch && !Matches(session, query)) continue;
                    matchedSessions.Add(session);
                }

                if (matchedSessions.Count == 0 && matchedPendings.Count == 0) continue;

                var hasLiveOrActive = wsPendings.Count > 0
                    || string.Equals(workspace.Cwd, _activeCwd, StringComparison.OrdinalIgnoreCase)
                    || viewSessions.Any(s => Terminal.IsOpen(s.File)
                        || Terminal.IsStarting(s.File)
                        || Terminal.HasExternalLive(s.File)
                        || string.Equals(s.File, _activeFile, StringComparison.OrdinalIgnoreCase));

                if (query.Length == 0 && !hasLiveOrActive)
                {
                    if (nonLiveWorkspacesShown >= _workspacePageLimit)
                    {
                        hiddenWorkspaceCount += 1;
                        continue;
                    }
                    nonLiveWorkspacesShown += 1;
                }

                var expanded = query.Length > 0 || !_collapsed.Contains(workspace.Cwd);
                var wsLimit = _workspaceLimits.GetValueOrDefault(workspace.Cwd, DefaultSessionsPerWorkspace);
                var effectiveLimit = query.Length > 0 ? searchBudget : wsLimit;

                var sessions = new List<SessionVm>();
                var shownFromDisk = 0;
                if (expanded)
                {
                    foreach (var p in matchedPendings)
                    {
                        visibleVmKeys.Add(p.Key);
                        sessions.Add(ToPendingVm(p));
                    }
                    foreach (var session in matchedSessions)
                    {
                        var mustShow = query.Length == 0 && (Terminal.IsOpen(session.File)
                            || Terminal.IsStarting(session.File)
                            || Terminal.HasExternalLive(session.File)
                            || string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase));
                        if (!mustShow && shownFromDisk >= effectiveLimit) continue;
                        visibleVmKeys.Add(session.File);
                        sessions.Add(ToVm(session, displayIds));
                        shownFromDisk += 1;
                    }
                    if (query.Length > 0)
                    {
                        searchBudget = Math.Max(0, searchBudget - shownFromDisk);
                        hiddenSearchMatches += Math.Max(0, matchedSessions.Count - shownFromDisk);
                    }
                }
                if (query.Length > 0 && sessions.Count == 0) continue;
                var remaining = query.Length == 0 && expanded ? Math.Max(0, matchedSessions.Count - shownFromDisk) : 0;

                var hasActiveChild = sessions.Any(s => s.Active);
                var runCount = viewSessions.Count(s => Terminal.IsWorking(s.File))
                               + wsPendings.Count(p => Terminal.IsWorking(p.Key));
                var openCount = viewSessions.Count(s => Terminal.IsOpen(s.File) || Terminal.IsStarting(s.File) || Terminal.HasExternalLive(s.File)) + wsPendings.Count;
                visibleWorkspaceKeys.Add(workspace.Cwd);
                var wsRow = GetOrUpdateWorkspaceRow(
                    workspace.Cwd,
                    workspace.Name,
                    expanded ? ChevronExpanded : ChevronCollapsed,
                    runCount,
                    openCount,
                    active: string.Equals(workspace.Cwd, _activeCwd, StringComparison.OrdinalIgnoreCase) && (!expanded || !hasActiveChild),
                    expanded: expanded);
                firstWorkspaceRow ??= wsRow;
                workspaceCount += 1;
                rows.Add(wsRow);
                if (expanded)
                {
                    foreach (var s in sessions) rows.Add(s);
                    if (remaining > 0)
                    {
                        rows.Add(new LoadMoreRowVm
                        {
                            WorkspaceCwd = workspace.Cwd,
                            Label = $"展开更多历史会话（还有 {remaining} 条）",
                        });
                    }
                }
            }

            if (query.Length > 0 && hiddenSearchMatches > 0)
            {
                rows.Add(new LoadMoreRowVm
                {
                    IsMoreSearch = true,
                    Label = $"加载更多搜索结果（还有 {hiddenSearchMatches} 条）",
                });
            }
            else if (hiddenWorkspaceCount > 0)
            {
                rows.Add(new LoadMoreRowVm
                {
                    IsMoreWorkspaces = true,
                    Label = $"加载更多工作区（已显示 {workspaceCount} / {workspaceCount + hiddenWorkspaceCount}）",
                });
            }
        }

        if (!_showArchived && _activeCwd is null && _activeKey is null && firstWorkspaceRow is not null)
        {
            firstWorkspaceRow.Active = true;
            _activeCwd = firstWorkspaceRow.Cwd;
            mutatedSignatureState = true;
        }

        ArchivedEmptyHint.Visibility = _showArchived && workspaceCount == 0 ? Visibility.Visible : Visibility.Collapsed;

        // 清理已不在列表里的旧 VM 缓存，避免字典持续持有已消失的会话与工作区（内存泄漏）。
        PruneSidebarCaches(visibleVmKeys, visibleWorkspaceKeys);

        var rowCount = rows.Count;
        var structureSame = _sidebarRows is not null && rows.SequenceEqual(_sidebarRows);

        if (mutatedSignatureState)
            _signature = Signature();

        if (!structureSame)
        {
            var layoutWatch = Stopwatch.StartNew();
            ApplySidebarRows(rows);

            var measureVersion = ++_renderMeasureVersion;
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (measureVersion != _renderMeasureVersion) return;
                layoutWatch.Stop();
                if (layoutWatch.ElapsedMilliseconds >= 1000)
                    TerminalWindow.Log($"警告：侧栏布局耗时 {layoutWatch.ElapsedMilliseconds} ms（rows={rowCount}, workspaces={workspaceCount}）");
            }));
        }
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();
        _collapsedArchiveSearch.Clear();
        _archivedLimit = 50;
        _searchLimit = MaxSearchResults;
        RenderCurrent();
    }

    private void UpdatePlaceholder()
    {
        var empty = Filter.Text.Length == 0;
        if (SearchPlaceholder is not null)
        {
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        }
        if (ClearFilterButton is not null)
        {
            ClearFilterButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        Filter.Text = "";
        Filter.Focus();
    }

    private void Refresh()
    {
        _vms.Clear();
        _wsRowVms.Clear();
        _indexedWorkspaces = null;
        // 与 _vms 同步失效，否则工具终端列表会继续绑定清空前的旧 VM。
        _lastUtilityKeys.Clear();
        Sessions.ClearCache();
        _signature = default;
        InvalidateSessionScan();
        RefreshUi(force: true, scheduleDiskReload: true);
    }

    private void ScrollSidebarToTop()
    {
        if (WorkspaceList.Template?.FindName("PART_ScrollViewer", WorkspaceList) is ScrollViewer sv)
            sv.ScrollToTop();
    }

    private void OnToggleArchivedView(object sender, RoutedEventArgs e)
    {
        _showArchived = ShowArchivedToggle.IsChecked == true;
        _archivedLimit = 50;
        RenderCurrent();
        ScrollSidebarToTop();
    }

    private void OnLoadMoreRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LoadMoreRowVm row }) return;
        e.Handled = true;
        if (row.IsArchived)
        {
            _archivedLimit += 100;
            RenderCurrent();
            return;
        }
        if (row.IsMoreWorkspaces)
        {
            _workspacePageLimit += 50;
            RenderCurrent();
            return;
        }
        if (row.IsMoreSearch)
        {
            _searchLimit += 60;
            RenderCurrent();
            return;
        }
        if (row.WorkspaceCwd is { Length: > 0 } cwd)
        {
            var current = _workspaceLimits.GetValueOrDefault(cwd, DefaultSessionsPerWorkspace);
            _workspaceLimits[cwd] = current + 40;
            if (Filter.Text.Trim().Length > 0) _searchLimit += 40;
            RenderCurrent();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.OemComma)
        {
            e.Handled = true;
            if (!e.IsRepeat) OpenSettings();
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.B)
        {
            if (Keyboard.FocusedElement is DependencyObject focused && InsideTerminal(focused)) return;
            e.Handled = true;
            SetSidebarOpen(SideColumn.Width.Value < 1);
        }
    }

    private void OnToggleSidebar(object sender, RoutedEventArgs e)
    {
        SetSidebarOpen(SideColumn.Width.Value < 1);
    }

    private void SetSidebarOpen(bool open)
    {
        if (open)
        {
            SideColumn.MinWidth = 150;
            SideColumn.Width = new GridLength(_savedSidebarWidth >= 150 ? _savedSidebarWidth : 345);
            Splitter.Visibility = Visibility.Visible;
            ToggleSidebar.ToolTip = "隐藏侧栏（Ctrl+B）";
        }
        else
        {
            if (SideColumn.Width.Value >= 150) _savedSidebarWidth = SideColumn.Width.Value;
            SideColumn.MinWidth = 0;
            SideColumn.Width = new GridLength(0);
            Splitter.Visibility = Visibility.Collapsed;
            ToggleSidebar.ToolTip = "显示侧栏（Ctrl+B）";
        }
    }

    /// 网页版「重启服务」的等价物：把开着的终端逐个关掉再按原会话重开。
    /// 必须串行，一次拉起一堆 pi 会把机器拖死。
}
