using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PiDesk;

public partial class MainWindow
{
    private void OnNewShell(object sender, RoutedEventArgs e)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        OpenShell(home);
    }

    private void OpenShell(string cwd)
    {
        var key = Terminal.OpenShell(cwd);
        if (key.Length == 0) return;
        SelectTemporaryTerminal(key, cwd, "终端");
        ScrollSidebarToTop();
    }

    private void SelectTemporaryTerminal(string key, string cwd, string title)
    {
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        _activeKey = key;
        _activeFile = null;
        _activeCwd = key.StartsWith("new:", StringComparison.Ordinal) ? cwd : null;
        SetHeader(title, cwd);
        RefreshUi(force: true);
    }

    /// 丢掉缓存并按磁盘现状异步重画侧栏，不动终端。

    private async void OnRestartAllTerminals(object sender, RoutedEventArgs e)
    {
        var targets = Terminal.CaptureRestartTargets();
        if (targets.Count == 0)
        {
            ShowHint("现在没有开着的终端。");
            return;
        }

        var busy = targets.Count(target => Terminal.IsWorking(target.Key));
        if (busy > 0)
        {
            var answer = MessageBox.Show(
                this,
                $"有 {busy} 个终端正在干活，重启会打断它们。已经落盘的消息不会丢，正在生成的那条会丢。\n\n继续？",
                "重启终端",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.OK) return;
        }

        RestartAllMenuItem.IsEnabled = false;
        try
        {
            RestartAllMenuItem.Header = "正在关闭全部终端…";
            var closed = await Task.WhenAll(targets.Select(target => Terminal.CloseAndWaitAsync(target.Key)));
            var skipped = 0;
            for (var index = 0; index < targets.Count && IsVisible; index++)
            {
                RestartAllMenuItem.Header = $"正在重启终端 {index + 1}/{targets.Count}…";
                var target = targets[index];
                if (!closed[index] || Terminal.GetTag(target.Key) != null)
                {
                    skipped++;
                    continue;
                }
                var nextKey = target.Kind == TerminalKind.Shell
                    ? Terminal.OpenShell(target.Cwd, activate: target.WasActive)
                    : Terminal.OpenSession(target.SessionFile, target.Cwd, activate: target.WasActive, createdByMcp: target.CreatedByMcp);
                if (target.WasActive && nextKey.Length > 0)
                {
                    _activeKey = nextKey;
                    _activeFile = IsTempKey(nextKey) ? null : nextKey;
                    EmptyHintOverlay.Visibility = Visibility.Collapsed;
                }

                var startWait = Stopwatch.StartNew();
                while (IsVisible && nextKey.Length > 0 && Terminal.IsStarting(nextKey) && startWait.Elapsed < TimeSpan.FromSeconds(4))
                    await Task.Delay(100);
                if (index + 1 < targets.Count)
                    await Task.Delay(200);
            }
            if (skipped > 0 && IsVisible) MessageBox.Show(this, $"有 {skipped} 个终端未确认关闭，已跳过重启。", "重启终端");
        }
        finally
        {
            RestartAllMenuItem.Header = "重启全部终端";
            RestartAllMenuItem.IsEnabled = true;
        }
        if (!IsVisible) return;
        if (_activeKey is { Length: > 0 } active && Terminal.ActivateKey(active))
            Terminal.FocusActive();
        Refresh();
    }

    private static bool IsTempKey(string key) =>
        key.StartsWith("new:", StringComparison.Ordinal)
        || key.StartsWith("shell:", StringComparison.Ordinal)
        || key.StartsWith("update:", StringComparison.Ordinal)
        || key.StartsWith("check:", StringComparison.Ordinal);

    private void OnSessionClick(object sender, MouseButtonEventArgs e)
    {
        if (InsideButton(e.OriginalSource)) return;
        if (sender is not FrameworkElement { DataContext: SessionVm session }) return;
        if (session.External && session.File is { } file && Terminal.HasExternalLive(file))
        {
            new SessionHistory(file, session.Caption) { Owner = this }.Show();
            return;
        }
        if (Filter.IsKeyboardFocusWithin && IsActive) Keyboard.ClearFocus();
        if (string.Equals(session.Key, _activeKey, StringComparison.OrdinalIgnoreCase) && Terminal.IsOpen(session.Key))
            Terminal.FocusActive(renewFocus: true);
        if (session.IsPending)
        {
            if (Terminal.ActivateKey(session.Key)) SelectTemporaryTerminal(session.Key, session.Cwd, session.Caption);
            return;
        }
        OpenTerminal(session.File, session.Cwd, session.Caption);
    }

    private void OnSessionStopClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SessionVm session }) return;
        e.Handled = true;
        CloseSession(session);
    }

    private void CloseSession(SessionVm session)
    {
        var tracked = Terminal.IsOpen(session.Key) || Terminal.IsStarting(session.Key);
        if (!tracked && session.File is { } extFile)
        {
            var externals = Terminal.ExternalTermsFor(extFile);
            if (externals.Count > 0)
            {
                var detail = string.Join("\n", externals.Select(e => $"• tag {e.Tag[..8]}（PID {e.Pid}，{(e.WorkingSince is not null ? "工作中" : "空闲")}）"));
                var warnText = externals.Any(e => e.WorkingSince is not null)
                    ? $"该会话存在正在工作的后台未托管 Pi 进程：\n{detail}\n\n强行终止会打断正在执行的任务，确定要终止吗？"
                    : $"该会话存在后台未托管 Pi 进程：\n{detail}\n\n确定要终止这些后台进程吗？";
                if (MessageBox.Show(this, warnText, "终止后台未托管 Pi", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
                {
                    var result = Terminal.RevalidateExternalsBeforeOpen(extFile, externals);
                    if (result != ExternalTakeoverResult.Clear)
                    {
                        var reason = result switch
                        {
                            ExternalTakeoverResult.HasLiveWindow => "检测到其他宿主、终端窗口或待恢复记录，未发送退出请求。请在原面板关闭该终端。",
                            ExternalTakeoverResult.KillFailed => "未能在 1.5 秒内确认退出。请稍后查看会话状态，或在原终端停止任务。",
                            _ => "进程状态已变化或无法核实，请刷新后重试。",
                        };
                        MessageBox.Show(this, reason, "后台会话");
                    }
                    RefreshUi(force: true);
                }
                return;
            }
        }
        if (tracked && !Terminal.CloseKey(session.Key))
        {
            MessageBox.Show(this, "终端服务未收到关闭请求，请重新连接后再试。", "关闭失败");
            return;
        }
        if (string.Equals(_activeKey, session.Key, StringComparison.OrdinalIgnoreCase)
            || (session.File is not null && string.Equals(_activeFile, session.File, StringComparison.OrdinalIgnoreCase)))
        {
            _activeKey = null;
            _activeFile = null;
            SetHeader("未打开会话", "");
            ShowHint(session.IsPending ? "终端已关闭。" : "终端已关闭，点左侧会话可继续。");
        }
        RefreshUi(force: true);
    }

    private void OnSessionContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: SessionVm session } } menu) return;
        foreach (var item in menu.Items)
        {
            if (item is MenuItem { Tag: "History" } history)
                history.Visibility = session.File is null ? Visibility.Collapsed : Visibility.Visible;
            if (item is MenuItem { Tag: "ToggleArchive" } mi)
            {
                mi.Header = session.Archived ? "取消归档" : "归档会话";
                break;
            }
        }
    }

    private void OnSessionArchiveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SessionVm session }) return;
        e.Handled = true;
        ToggleArchiveSession(session);
    }

    private void ToggleArchiveSession(SessionVm session)
    {
        if (session.File is not { } file)
        {
            CloseSession(session);
            return;
        }
        var nextArchived = !Sessions.IsArchived(file);
        if (!Sessions.SetArchived(file, nextArchived, session.UpdatedAt))
            MessageBox.Show(this, "保存归档索引失败，请检查文件权限或日志。", "归档状态未保存");
        RefreshUi(force: true);
    }

    private void DeleteSessionPermanently(SessionVm session)
    {
        if (session.File is not { } file)
        {
            CloseSession(session);
            return;
        }
        if (Terminal.OpenSessionFiles().Contains(file))
        {
            MessageBox.Show(this, "该会话仍有正在运行或关闭中的 Pi 终端/后台进程，请先关闭后再永久删除。", "无法删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        long? expectedLen = null;
        DateTime? expectedMtimeUtc = null;
        try
        {
            var fi = new FileInfo(file);
            if (fi.Exists)
            {
                expectedLen = fi.Length;
                expectedMtimeUtc = fi.LastWriteTimeUtc;
            }
        }
        catch
        {
        }
        if (expectedLen is null || expectedMtimeUtc is null)
        {
            MessageBox.Show(this, "无法读取文件信息，请刷新会话列表后重试。", "取消删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var answer = MessageBox.Show(
            this,
            $"确定要永久删除会话「{session.Caption}」吗？\n\n磁盘文件将被直接删除，此操作无法撤销：\n{file}",
            "永久删除会话",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;

        // 确认后再次实时复核（含文件长度与写入时间），防止弹框期间被外部进程修改或重新打开。
        if (!ConfirmTerminalSnapshot()) return;
        if (Terminal.OpenSessionFiles().Contains(file))
        {
            MessageBox.Show(this, "该会话刚被重新打开或仍在运行中，已取消永久删除。", "取消删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Sessions.DeletePermanently(file, expectedLen, expectedMtimeUtc);
            _indexedWorkspaces = null;
            foreach (var ws in _loaded)
                ws.Sessions.RemoveAll(s => string.Equals(s.File, file, StringComparison.OrdinalIgnoreCase));
            _loaded.RemoveAll(ws => ws.Sessions.Count == 0);
            _vms.Remove(file);
            if (string.Equals(_activeFile, file, StringComparison.OrdinalIgnoreCase))
            {
                _activeKey = null;
                _activeFile = null;
                SetHeader("未打开会话", "");
                ShowHint("会话已永久删除。");
            }
            InvalidateSessionScan();
            RefreshUi(force: true, scheduleDiskReload: true);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"删除失败：{error.Message}", "Pi 面板", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static SessionVm? MenuSession(object sender) =>
        (sender as MenuItem)?.Parent is ContextMenu { PlacementTarget: FrameworkElement { DataContext: SessionVm session } }
            ? session
            : null;

    private void OnSessionMenuHistory(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is { File: { } file } session)
            new SessionHistory(file, session.Caption) { Owner = this }.Show();
    }

    private void OnSessionMenuRestart(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        var nextKey = Terminal.RestartKey(session.Key);
        if (nextKey is not { Length: > 0 })
        {
            // 没开着就没有可重启的，当成「打开」处理
            if (session.IsPending)
            {
                Terminal.ActivateKey(session.Key);
                EmptyHintOverlay.Visibility = Visibility.Collapsed;
                return;
            }
            OpenTerminal(session.File, session.Cwd, session.Caption);
            return;
        }

        _activeKey = nextKey;
        _activeFile = IsTempKey(nextKey) ? null : nextKey;
        _activeCwd = session.Cwd;
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        SetHeader(session.Caption, session.Cwd);
        RefreshUi(force: true);
    }

    private void OnSessionMenuClose(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        CloseSession(session);
    }

    private void OnSessionMenuArchive(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        ToggleArchiveSession(session);
    }

    private void OnSessionMenuDelete(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        DeleteSessionPermanently(session);
    }

    private void OnSessionMenuCopyPath(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        if (session.File is not { } text) return;
        try
        {
            Clipboard.SetText(text);
            ShowHint("已复制：" + text);
        }
        catch (Exception error)
        {
            ShowHint("复制失败：" + error.Message);
        }
    }

    private void OpenTerminal(string? sessionFile, string cwd, string title)
    {
        var alreadyOpen = sessionFile is not null && (Terminal.IsOpen(sessionFile) || Terminal.IsStarting(sessionFile));
        if (!alreadyOpen && !Directory.Exists(cwd))
        {
            MessageBox.Show(this, $"工作区目录不存在或已被移动：\n{cwd}", "无法打开会话", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!alreadyOpen && sessionFile is not null)
        {
            if (!File.Exists(sessionFile))
            {
                MessageBox.Show(this, $"会话文件不存在：\n{sessionFile}", "无法打开会话", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshUi(force: true, scheduleDiskReload: true);
                return;
            }
            if (!Sessions.HasValidSessionHeader(sessionFile))
            {
                MessageBox.Show(
                    this,
                    $"该会话文件缺少有效的 Pi 会话头（首行不是 session 记录），Pi CLI 无法直接加载：\n{sessionFile}\n\n请检查原文件是否被截断或移至旧版 sessions-trash。",
                    "会话文件异常",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }
        if (sessionFile is not null && !alreadyOpen)
        {
            var check = Terminal.RevalidateExternalsBeforeOpen(sessionFile);
            if (check is ExternalTakeoverResult.HasLiveWindow or ExternalTakeoverResult.UnknownError or ExternalTakeoverResult.KillFailed)
            {
                var msg = check switch
                {
                    ExternalTakeoverResult.HasLiveWindow => "检测到该会话仍存在活跃的 Windows Terminal 窗口，已阻止重复打开以避免写坏会话文件。",
                    ExternalTakeoverResult.KillFailed => "旧后台 Pi 进程未能在限时内退出，已阻止重复打开以避免写坏会话文件。",
                    _ => "暂时无法确认后台终端状态，为避免重复打开写坏会话文件，请稍后重试。",
                };
                MessageBox.Show(this, msg, "无法安全打开会话", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (check is ExternalTakeoverResult.HasWorking or ExternalTakeoverResult.HasIdle)
            {
                var busy = Terminal.ExternalTermsFor(sessionFile);
                var desc = string.Join("\n", busy.Select(e => $"• tag {e.Tag[..8]}（PID {e.Pid}，{(e.WorkingSince is null ? "空闲" : "工作中")}）"));
                var answer = MessageBox.Show(
                    this,
                    $"该会话已在后台运行：\n{desc}\n\n是否先终止后台进程并在当前窗口重新打开？\n（选「否」则保持后台继续运行）",
                    "后台会话已打开",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;
                var retry = Terminal.RevalidateExternalsBeforeOpen(sessionFile, busy);
                if (retry != ExternalTakeoverResult.Clear)
                {
                    MessageBox.Show(this, "接管旧后台进程未完成（窗口重新出现或进程尚未退出），已取消打开。", "无法安全打开会话", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
        }
        var key = Terminal.OpenSession(sessionFile, cwd);
        if (key.Length == 0) return;
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        _activeCwd = cwd;
        _activeKey = key;
        _activeFile = sessionFile;
        _collapsed.Remove(cwd);
        SetHeader(title, cwd);
        RefreshUi(force: true);
    }
}
