using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace PiDesk;

public partial class MainWindow
{
    private void OnAddWorkspace(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择文件夹，新建工作区并开会话" };
        if (!string.IsNullOrEmpty(_activeCwd) && Directory.Exists(_activeCwd))
        {
            dialog.InitialDirectory = _activeCwd;
        }
        if (dialog.ShowDialog(this) != true) return;
        OpenTerminal(null, dialog.FolderName, "新会话");
    }

    private void OnWorkspaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (InsideButton(e.OriginalSource)) return;
        if (sender is UIElement row && row.CaptureMouse()) _dragStart = e.GetPosition(this);
    }

    private void OnWorkspaceMouseMove(object sender, MouseEventArgs e)
    {
        if (_showArchived || e.LeftButton != MouseButtonState.Pressed || _dragStart is null || _isDragging) return;
        if (sender is not FrameworkElement { IsMouseCaptured: true, DataContext: WorkspaceRowVm workspace } row) return;

        var delta = e.GetPosition(this) - _dragStart.Value;
        if (Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance * 1.5) return;

        _dragStart = null;
        row.ReleaseMouseCapture();
        _isDragging = true;
        try
        {
            DragDrop.DoDragDrop(row, new DataObject("PiDesk.Workspace", workspace.Cwd), DragDropEffects.Move);
        }
        finally
        {
            ClearWorkspaceMarker();
            _isDragging = false;
            RefreshUi(force: true);
        }
    }

    private sealed class WorkspaceMarker(UIElement row, bool after, Pen pen) : Adorner(row)
    {
        public bool After => after;

        protected override void OnRender(DrawingContext drawingContext)
        {
            var y = after ? ActualHeight - 1 : 1;
            drawingContext.DrawLine(pen, new Point(0, y), new Point(ActualWidth, y));
        }
    }

    private WorkspaceMarker? _workspaceMarker;

    private void ClearWorkspaceMarker()
    {
        if (_workspaceMarker is null) return;
        AdornerLayer.GetAdornerLayer(_workspaceMarker.AdornedElement)?.Remove(_workspaceMarker);
        _workspaceMarker = null;
    }

    private static string? WorkspaceOf(object item) => item switch
    {
        WorkspaceRowVm workspace => workspace.Cwd,
        SessionVm { IsUtility: false } session => session.Cwd,
        LoadMoreRowVm more => more.WorkspaceCwd,
        _ => null,
    };

    private void OnWorkspaceDragOver(object sender, DragEventArgs e) => UpdateWorkspaceDrop(e, false);

    private void OnWorkspaceDragLeave(object sender, DragEventArgs e) => ClearWorkspaceMarker();

    private void OnWorkspaceDrop(object sender, DragEventArgs e) => UpdateWorkspaceDrop(e, true);

    private void UpdateWorkspaceDrop(DragEventArgs e, bool drop)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!_isDragging || _showArchived || e.Data.GetData("PiDesk.Workspace") is not string source
            || WorkspaceList.InputHitTest(e.GetPosition(WorkspaceList)) is not DependencyObject hit
            || ItemsControl.ContainerFromElement(WorkspaceList, hit) is not FrameworkElement container
            || WorkspaceOf(container.DataContext) is not string target
            || string.Equals(target, source, StringComparison.OrdinalIgnoreCase))
        {
            ClearWorkspaceMarker();
            return;
        }

        // 标题、会话和“更多历史”在虚拟列表里是平级行，插入线只能画在整组外侧。
        var generator = WorkspaceList.ItemContainerGenerator;
        var index = generator.IndexFromContainer(container);
        var first = index;
        var last = index;
        bool SameGroup(int i) => string.Equals(WorkspaceOf(WorkspaceList.Items[i]), target, StringComparison.OrdinalIgnoreCase);
        while (first > 0 && SameGroup(first - 1)) first--;
        while (last + 1 < WorkspaceList.Items.Count && SameGroup(last + 1)) last++;
        var top = generator.ContainerFromIndex(first) as FrameworkElement;
        var bottom = generator.ContainerFromIndex(last) as FrameworkElement;
        var after = top is null || (bottom is not null && e.GetPosition(top).Y > bottom.ActualHeight - e.GetPosition(bottom).Y);
        var edge = after ? bottom : top;
        if (edge is null || AdornerLayer.GetAdornerLayer(edge) is not { } layer)
        {
            ClearWorkspaceMarker();
            return;
        }
        e.Effects = DragDropEffects.Move;
        if (drop)
        {
            ClearWorkspaceMarker();
            MoveWorkspace(source, target, after);
            return;
        }
        if (_workspaceMarker?.AdornedElement == edge && _workspaceMarker.After == after) return;
        ClearWorkspaceMarker();
        _workspaceMarker = new WorkspaceMarker(edge, after, new Pen((Brush)FindResource("Accent"), 2)) { IsHitTestVisible = false };
        layer.Add(_workspaceMarker);
    }

    private void MoveWorkspace(string fromCwd, string toCwd, bool after)
    {
        if (string.Equals(fromCwd, toCwd, StringComparison.OrdinalIgnoreCase)) return;
        var order = OrderedWorkspaces().Select(w => w.Cwd).ToList();
        var from = order.FindIndex(c => string.Equals(c, fromCwd, StringComparison.OrdinalIgnoreCase));
        if (from < 0) return;
        order.RemoveAt(from);
        var to = order.FindIndex(c => string.Equals(c, toCwd, StringComparison.OrdinalIgnoreCase));
        if (to < 0) return;
        if (after) to += 1;
        if (to == from) return;
        order.Insert(to, fromCwd);
        _workOrder = order;
        _hasCustomWorkOrder = true;
        SaveWindow();
    }

    private void OnWorkspaceClick(object sender, MouseButtonEventArgs e)
    {
        if (_dragStart is null || sender is not UIElement { IsMouseCaptured: true } row) return;
        _dragStart = null;
        row.ReleaseMouseCapture();
        if (!row.IsMouseOver || InsideButton(e.OriginalSource)) return;
        if (sender is not FrameworkElement { DataContext: WorkspaceRowVm workspace }) return;
        if (!_showArchived && Filter.Text.Trim().Length > 0) return;
        if (!_showArchived) _activeCwd = workspace.Cwd;
        var collapsed = _showArchived ? CollapsedArchiveWorkspaces : _collapsed;
        if (!collapsed.Remove(workspace.Cwd)) collapsed.Add(workspace.Cwd);
        RenderCurrent();
    }

    private void OnWorkspaceShell(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WorkspaceRowVm workspace }) return;
        e.Handled = true;
        OpenShell(workspace.Cwd);
    }

    private void OnWorkspaceNew(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WorkspaceRowVm workspace }) return;
        e.Handled = true;
        OpenTerminal(null, workspace.Cwd, "新会话");
    }

    private static WorkspaceRowVm? MenuWorkspace(object sender) =>
        (sender as MenuItem)?.Parent is ContextMenu { PlacementTarget: FrameworkElement { DataContext: WorkspaceRowVm workspace } }
            ? workspace
            : null;

    private List<SessionItem> WorkspaceSessions(string cwd) =>
        _loaded.FirstOrDefault(ws => string.Equals(ws.Cwd, cwd, StringComparison.OrdinalIgnoreCase))?.Sessions.ToList()
        ?? new List<SessionItem>();

    private void OnWorkspaceContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: WorkspaceRowVm workspace } } menu) return;
        var sessions = WorkspaceSessions(workspace.Cwd);
        var archived = Sessions.SnapshotArchived();
        var folderExists = Directory.Exists(workspace.Cwd);
        foreach (var item in menu.Items)
        {
            if (item is not MenuItem mi) continue;
            switch (mi.Tag)
            {
                case "NeedsFolder":
                    mi.IsEnabled = folderExists;
                    break;
                case "ToggleArchive":
                    mi.Header = _showArchived ? "取消归档整个工作区" : "归档整个工作区";
                    mi.IsEnabled = _showArchived
                        ? sessions.Any(s => archived.Contains(s.File))
                        : sessions.Any(s => !archived.Contains(s.File));
                    break;
                case "Delete":
                    mi.IsEnabled = sessions.Count > 0;
                    break;
            }
        }
    }

    private void OnWorkspaceMenuNew(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is { } workspace) OpenTerminal(null, workspace.Cwd, "新会话");
    }

    private void OnWorkspaceMenuShell(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is { } workspace) OpenShell(workspace.Cwd);
    }

    private void OnWorkspaceMenuReveal(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is not { } workspace) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{workspace.Cwd}\"") { UseShellExecute = true });
        }
        catch (Win32Exception error)
        {
            ShowHint("无法打开文件夹：" + error.Message);
        }
    }

    private void OnWorkspaceMenuCopyPath(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is not { } workspace) return;
        try
        {
            Clipboard.SetText(workspace.Cwd);
            ShowHint("已复制：" + workspace.Cwd);
        }
        catch (Exception error)
        {
            ShowHint("复制失败：" + error.Message);
        }
    }

    private void OnWorkspaceMenuArchive(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is not { } workspace) return;
        var sessions = WorkspaceSessions(workspace.Cwd);
        if (_showArchived)
        {
            if (Sessions.UnarchiveMany(sessions.Select(s => s.File)) == 0 && sessions.Any(s => Sessions.IsArchived(s.File)))
                MessageBox.Show(this, "保存归档索引失败，请检查文件权限或日志。", "归档状态未保存");
            RefreshUi(force: true);
            return;
        }

        // 和单条归档一致：开着终端的会话不归档，留在列表里。
        if (!ConfirmTerminalSnapshot()) return;
        var open = Terminal.OpenSessionFiles();
        var pending = sessions.Where(s => !Sessions.IsArchived(s.File)).ToList();
        var targets = pending.Where(s => !open.Contains(s.File)).ToList();
        var archivedCount = Sessions.ArchiveMany(targets);
        if (archivedCount == 0 && targets.Count > 0)
            MessageBox.Show(this, "保存归档索引失败，请检查文件权限或日志。", "归档状态未保存");
        RefreshUi(force: true);
        var skipped = pending.Count - targets.Count;
        if (skipped > 0)
            MessageBox.Show(this,
                $"已归档 {archivedCount} 个会话。\n\n{skipped} 个会话的终端仍开着，已跳过；关闭终端后可再次归档。",
                "归档工作区", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnWorkspaceMenuDelete(object sender, RoutedEventArgs e)
    {
        if (MenuWorkspace(sender) is not { } workspace) return;
        if (!ConfirmTerminalSnapshot()) return;
        var sessions = WorkspaceSessions(workspace.Cwd);
        var open = Terminal.OpenSessionFiles();

        // 在确认框弹出前记下长度和修改时间，确认期间文件有新写入的会话会在删除时被跳过。
        var candidates = new List<Sessions.DeleteCandidate>();
        foreach (var session in sessions)
        {
            if (open.Contains(session.File)) continue;
            try
            {
                var fi = new FileInfo(session.File);
                if (fi.Exists) candidates.Add(new Sessions.DeleteCandidate(session.File, fi.Length, fi.LastWriteTimeUtc));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        var skippedOpen = sessions.Count(s => open.Contains(s.File));
        if (candidates.Count == 0)
        {
            MessageBox.Show(this,
                skippedOpen > 0 ? "这个工作区的会话都还开着终端，请先关闭后再删除。" : "这个工作区没有可删除的会话文件。",
                "无法删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var archivedSet = Sessions.SnapshotArchived();
        var archivedCount = candidates.Count(c => archivedSet.Contains(c.File));
        var message = $"确定要永久删除工作区「{workspace.Name}」的 {candidates.Count} 个会话吗？"
            + (archivedCount > 0 ? $"（其中 {archivedCount} 个已归档）" : "")
            + "\n\n会话记录文件将被直接删除，此操作无法撤销。项目文件夹本身不会被删除：\n"
            + workspace.Cwd;
        if (skippedOpen > 0) message += $"\n\n另有 {skippedOpen} 个会话的终端仍开着，将被跳过。";
        if (MessageBox.Show(this, message, "永久删除工作区的会话", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        // 确认后实时复核，跳过确认期间被重新打开的会话。
        if (!ConfirmTerminalSnapshot()) return;
        var freshOpen = Terminal.OpenSessionFiles();
        var safe = candidates.Where(c => !freshOpen.Contains(c.File)).ToList();
        var (removed, deleted, skippedChanged, failed) = Sessions.DeleteManyPermanently(safe);
        ForgetRemovedSessions(removed);

        var skipped = skippedOpen + (candidates.Count - safe.Count) + skippedChanged;
        var parts = new List<string> { $"已永久删除 {deleted} 个会话" };
        if (skipped > 0) parts.Add($"跳过 {skipped} 个已打开或发生变化的会话");
        if (failed > 0) parts.Add($"{failed} 个删除失败");
        var summary = string.Join("，", parts) + "。";
        if (skipped > 0 || failed > 0)
            MessageBox.Show(this, summary, "永久删除工作区的会话", MessageBoxButton.OK, MessageBoxImage.Information);
        else if (_activeKey is null)
            ShowHint(summary);
    }
}
