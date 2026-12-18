using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Controls;

namespace PiDesk;

public partial class MainWindow
{
    // 只替换前后相同部分之间的那一段。整体换 ItemsSource 会让虚拟化面板丢掉已测量的行高，
    // 按估算行高把原像素偏移重新定位，工作区行与会话行高度不同，于是滚动后反复展开/折叠时列表会一点点漂移。
    // 变化段过大（切换搜索、归档视图等）时逐条通知反而更慢，仍整体替换并按像素偏移恢复。
    private void ApplySidebarRows(List<object> rows)
    {
        const int maxIncrementalChanges = 200;
        var current = _sidebarRows;
        if (current is not null)
        {
            var prefix = 0;
            while (prefix < rows.Count && prefix < current.Count && Equals(rows[prefix], current[prefix])) prefix++;
            var suffix = 0;
            while (suffix < rows.Count - prefix && suffix < current.Count - prefix
                   && Equals(rows[^(suffix + 1)], current[current.Count - 1 - suffix]))
                suffix++;
            var removed = current.Count - prefix - suffix;
            var inserted = rows.Count - prefix - suffix;
            if (removed + inserted <= maxIncrementalChanges)
            {
                for (var i = removed - 1; i >= 0; i--) current.RemoveAt(prefix + i);
                for (var i = 0; i < inserted; i++) current.Insert(prefix + i, rows[prefix + i]);
                return;
            }
        }

        var scroll = WorkspaceList.Template?.FindName("PART_ScrollViewer", WorkspaceList) as ScrollViewer;
        var savedOffset = scroll?.VerticalOffset ?? 0;
        _sidebarRows = new ObservableCollection<object>(rows);
        WorkspaceList.ItemsSource = _sidebarRows;
        if (savedOffset > 0 && scroll is not null) scroll.ScrollToVerticalOffset(savedOffset);
    }

    private void PruneSidebarCaches(HashSet<string> visibleSessions, HashSet<string> visibleWorkspaces)
    {
        if (_vms.Count > visibleSessions.Count)
        {
            foreach (var staleKey in _vms.Keys.Where(key => !visibleSessions.Contains(key)).ToList())
                _vms.Remove(staleKey);
        }
        if (_wsRowVms.Count > visibleWorkspaces.Count)
        {
            foreach (var staleKey in _wsRowVms.Keys.Where(key => !visibleWorkspaces.Contains(key)).ToList())
                _wsRowVms.Remove(staleKey);
        }
    }

    private WorkspaceRowVm GetOrUpdateWorkspaceRow(string cwd, string name, string chevron, int runCount, int openCount, bool active, bool expanded)
    {
        if (!_wsRowVms.TryGetValue(cwd, out var vm))
        {
            vm = new WorkspaceRowVm
            {
                Cwd = cwd,
                Name = name,
                ChevronGeometry = chevron,
            };
            _wsRowVms[cwd] = vm;
        }
        vm.ChevronGeometry = chevron;
        vm.Counts = new CountsVm
        {
            Run = runCount.ToString(CultureInfo.InvariantCulture),
            Open = openCount.ToString(CultureInfo.InvariantCulture),
            Idle = Math.Max(0, openCount - runCount).ToString(CultureInfo.InvariantCulture),
        };
        vm.Active = active;
        vm.Expanded = expanded;
        return vm;
    }

    private int SessionRank(SessionItem session)
    {
        if (Terminal.IsWorking(session.File)) return 0;
        if (Terminal.IsOpen(session.File) || Terminal.IsStarting(session.File) || Terminal.HasExternalLive(session.File)) return 1;
        return 2;
    }

    private static bool Matches(SessionItem session, string query) =>
        session.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || session.Caption.Contains(query, StringComparison.OrdinalIgnoreCase)
        || session.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)
        || session.Cwd.Contains(query, StringComparison.OrdinalIgnoreCase);

    private SessionVm ToPendingVm(PendingTerminalInfo pending)
    {
        if (!_vms.TryGetValue(pending.Key, out var vm))
        {
            vm = new SessionVm
            {
                Key = pending.Key,
                Cwd = pending.Cwd,
                IsUtility = pending.Kind != TerminalKind.Session,
            };
            _vms[pending.Key] = vm;
        }
        vm.Caption = pending.Kind switch
        {
            TerminalKind.Update => "Pi 更新",
            TerminalKind.Check => "环境自检",
            TerminalKind.Shell => "终端",
            _ => "新会话",
        };
        vm.Status = pending.Starting ? SessionStatus.Starting : pending.Working ? SessionStatus.Working : SessionStatus.Idle;
        vm.TooltipText = $"{vm.Caption}\n{vm.StateTip}\n\n工作目录  {pending.Cwd}";
        vm.UpdatedAt = pending.StartedAt;
        vm.WorkingSince = vm.Status == SessionStatus.Working ? Terminal.WorkingSince(pending.Key) : null;
        vm.Active = string.Equals(pending.Key, _activeKey, StringComparison.OrdinalIgnoreCase);
        return vm;
    }

    /// 会话 id 是 UUIDv7，前 8 位是毫秒时间戳的高位，同一分钟不到建的会话前 8 位完全相同；
    /// 后 8 位是随机段，所以显示后 8 位，撞了再往左多取几位。
    private static Dictionary<string, string> ShortIds(List<WorkspaceItem> workspaces)
    {
        var ids = workspaces
            .SelectMany(w => w.Sessions)
            .Select(s => s.Id)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var suffixCounts = new Dictionary<string, int>(ids.Count, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var len = Math.Min(8, id.Length);
            var key = id[^len..];
            suffixCounts[key] = suffixCounts.GetValueOrDefault(key) + 1;
        }

        var map = new Dictionary<string, string>(ids.Count, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var length = Math.Min(8, id.Length);
            var text = id[^length..];
            if (suffixCounts.GetValueOrDefault(text) > 1)
            {
                while (length < id.Length && length < 13
                       && ids.Any(other => other != id && other.EndsWith(id[^length..], StringComparison.Ordinal)))
                {
                    length += 1;
                }
                text = id[^length..];
                if (ids.Any(other => other != id && other.EndsWith(text, StringComparison.Ordinal)))
                {
                    text = (id.Length > 4 ? id[..4] : "") + "…" + text;
                }
            }
            map[id] = text;
        }
        return map;
    }

    private static string ShortIdFor(SessionItem session, Dictionary<string, string> displayIds)
    {
        if (displayIds.TryGetValue(session.Id, out var shortId)) return shortId;
        return session.Id.Length > 8 ? session.Id[^8..] : session.Id;
    }

    private SessionVm ToVm(SessionItem session, Dictionary<string, string> displayIds)
    {
        if (!_vms.TryGetValue(session.File, out var vm))
        {
            vm = new SessionVm
            {
                Key = session.File,
                File = session.File,
                Cwd = session.Cwd,
            };
            _vms[session.File] = vm;
        }

        var starting = Terminal.IsStarting(session.File);
        var open = Terminal.IsOpen(session.File);
        var external = Terminal.ExternalTermsFor(session.File);
        var since = Terminal.WorkingSince(session.File);
        vm.Status = starting ? SessionStatus.Starting
            : since is not null ? SessionStatus.Working
            : (open || external.Count > 0) ? SessionStatus.Idle : SessionStatus.Closed;
        vm.External = external.Count > 0 && !open && !starting;
        vm.Caption = session.Caption;
        var shortId = ShortIdFor(session, displayIds);
        var summary = string.IsNullOrWhiteSpace(session.Detail) ? "" : $"\n\n首句  {session.Detail}";
        var externalHint = external.Count == 0
            ? ""
            : "\n\n其他终端中的 Pi："
              + string.Join("，", external.Select(e => $"{e.Tag[..8]} (PID {e.Pid} · {(e.WorkingSince is not null ? "工作中" : "空闲")})"))
              + "\n可右键只读查看最近对话，原终端会继续运行。";
        vm.TooltipText = $"{session.Caption}\n会话 ID  {shortId} · {vm.StateTip}{summary}{externalHint}\n\n工作目录  {session.Cwd}\n会话文件  {session.File}";
        vm.UpdatedAt = session.UpdatedAt;
        vm.WorkingSince = since;
        vm.Archived = Sessions.IsArchived(session.File);
        vm.Active = string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase);
        return vm;
    }

    private void UpdateTimes()
    {
        var now = DateTime.Now;
        var anyWorking = false;
        foreach (var vm in _vms.Values)
        {
            if (vm.WorkingSince is { } started)
            {
                anyWorking = true;
                vm.TimeText = FormatWorkingDuration(now - started);
            }
            else
            {
                vm.TimeText = FormatRelativeAge(now - vm.UpdatedAt);
            }
        }
        var targetInterval = anyWorking ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(15);
        if (_clock.Interval != targetInterval) _clock.Interval = targetInterval;
    }

    private static string FormatRelativeAge(TimeSpan span)
    {
        var seconds = Math.Max(0, (int)span.TotalSeconds);
        if (seconds < 60) return "刚刚";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes}分钟前";
        var hours = minutes / 60;
        if (hours < 24) return $"{hours}小时前";
        var days = hours / 24;
        if (days < 30) return $"{days}天前";
        if (days < 365) return $"{days / 30}个月前";
        return $"{days / 365}年前";
    }

    private static string FormatWorkingDuration(TimeSpan span)
    {
        var seconds = Math.Max(0, (int)span.TotalSeconds);
        if (seconds < 60) return $"{seconds}秒";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes}分{seconds % 60}秒";
        var hours = minutes / 60;
        if (hours < 24) return $"{hours}时{minutes % 60}分";
        return $"{hours / 24}天{hours % 24}时";
    }
}
