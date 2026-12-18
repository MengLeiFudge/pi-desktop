using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace PiDesk;

/// 工作区行右边的「处理中 / 开着」计数。
public sealed class CountsVm
{
    public string Run { get; init; } = "0";

    public string Open { get; init; } = "0";

    // 已打开但没在处理的终端数，即 Open - Run（启动中的也算在这里）。
    public string Idle { get; init; } = "0";

    public bool HasRun => Run != "0";

    public bool HasIdle => Idle != "0";

    public bool HasOpen => Open != "0";
}

public enum SessionStatus { Closed, Starting, Idle, Working }

/// 会话行（也兼容还没落盘的 PI 新会话 / SH 普通终端）。
public sealed class SessionVm : INotifyPropertyChanged
{
    private string _caption = "";
    private string _tooltipText = "";
    private bool _active;
    private bool _archived;
    private bool _external;
    private SessionStatus _status;
    private string _timeText = "";

    public required string Key { get; init; }

    public string? File { get; init; }

    public required string Cwd { get; init; }

    public string Caption
    {
        get => _caption;
        set { if (_caption == value) return; _caption = value; OnPropertyChanged(nameof(Caption)); }
    }

    public string TooltipText
    {
        get => _tooltipText;
        set { if (_tooltipText == value) return; _tooltipText = value; OnPropertyChanged(nameof(TooltipText)); }
    }

    public bool Active
    {
        get => _active;
        set { if (_active == value) return; _active = value; OnPropertyChanged(nameof(Active)); }
    }

    public bool Archived
    {
        get => _archived;
        set
        {
            if (_archived == value) return;
            _archived = value;
            OnPropertyChanged(nameof(Archived));
            OnPropertyChanged(nameof(ArchiveTip));
        }
    }

    public bool External
    {
        get => _external;
        set { if (_external == value) return; _external = value; OnPropertyChanged(nameof(External)); }
    }

    public string ArchiveTip => Archived ? "取消归档" : "归档会话";

    public bool IsUtility { get; init; }

    public Thickness RowMargin => IsUtility ? new Thickness(0, 0, 0, 2) : new Thickness(8, 0, 0, 2);

    // 终端区的行不缩进，内边距补上缩进量，让状态点和标题与工作区下的会话行落在同一列。
    public Thickness ContentMargin => IsUtility ? new Thickness(22, 0, 0, 0) : new Thickness(14, 0, 0, 0);

    public bool IsPending => File is null;

    public bool IsRunning => Status != SessionStatus.Closed;

    public string CloseTip => IsPending ? "关闭终端" : "关闭终端（保留会话记录）";

    public SessionStatus Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(StateTip));
        }
    }

    public string StateTip => Status switch
    {
        SessionStatus.Starting => "正在启动",
        SessionStatus.Working => "工作中",
        SessionStatus.Idle => "已打开 · 空闲",
        _ => "终端未打开",
    };

    public DateTime UpdatedAt { get; set; }

    public DateTime? WorkingSince { get; set; }

    public string TimeText
    {
        get => _timeText;
        set
        {
            if (_timeText == value) return;
            _timeText = value;
            OnPropertyChanged(nameof(TimeText));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class WorkspaceRowVm : INotifyPropertyChanged
{
    private string _chevronGeometry = "";
    private CountsVm _counts = new();
    private bool _active;
    private bool _expanded = true;

    public required string Cwd { get; init; }

    public required string Name { get; init; }

    public required string ChevronGeometry
    {
        get => _chevronGeometry;
        set { if (_chevronGeometry == value) return; _chevronGeometry = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChevronGeometry))); }
    }

    public CountsVm Counts
    {
        get => _counts;
        set
        {
            if (_counts.Run == value.Run && _counts.Open == value.Open) return;
            _counts = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Counts)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToolTip)));
        }
    }

    public string ToolTip => !Counts.HasOpen
        ? Cwd
        : $"{Cwd}\n已打开 {Counts.Open} 个终端：" + string.Join("，",
            new[] { Counts.HasRun ? $"{Counts.Run} 个处理中" : null, Counts.HasIdle ? $"{Counts.Idle} 个空闲" : null }
                .Where(part => part is not null));

    public bool Active
    {
        get => _active;
        set { if (_active == value) return; _active = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Active))); }
    }

    public bool Expanded
    {
        get => _expanded;
        set { if (_expanded == value) return; _expanded = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Expanded))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record LoadMoreRowVm
{
    public string? WorkspaceCwd { get; init; }

    public bool IsArchived { get; init; }

    public bool IsMoreWorkspaces { get; init; }

    public bool IsMoreSearch { get; init; }

    public required string Label { get; init; }

    private bool IsFooterButton => IsArchived || IsMoreWorkspaces || IsMoreSearch;

    public Thickness RowMargin => IsFooterButton ? new Thickness(0, 6, 0, 8) : new Thickness(8, 0, 0, 2);

    // 行内「加载更多」的文字与会话标题同列。
    public Thickness RowPadding => IsFooterButton ? new Thickness(8, 0, 8, 0) : new Thickness(33, 0, 8, 0);

    public double RowHeight => IsFooterButton ? 30 : 26;

    public HorizontalAlignment TextAlign => IsFooterButton ? HorizontalAlignment.Center : HorizontalAlignment.Left;

    public double TextSize => IsFooterButton ? 13 : 12;

    public Brush ButtonBg => IsFooterButton
        ? (Brush)Application.Current.FindResource("Layer")
        : Brushes.Transparent;

    public Brush ButtonBorder => IsFooterButton
        ? (Brush)Application.Current.FindResource("BorderStrong")
        : Brushes.Transparent;

    public Thickness ButtonBorderThickness => IsFooterButton ? new Thickness(1) : new Thickness(0);
}

/// 真正虚拟化且屏蔽 UI Automation 全量数据项枚举的侧栏列表控件：
/// 仅为当前视口内已实现的少量可见容器提供 AutomationPeer（O(视口行数)），
/// 彻底避免上千工作区/会话在 RDP / ToDesk / 输入法等 UIA 客户端存在时卡死 UI 线程。
public sealed class VirtualizedSidebarList : ItemsControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new RealizedOnlySidebarAutomationPeer(this);

    private sealed class RealizedOnlySidebarAutomationPeer(VirtualizedSidebarList owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override List<AutomationPeer> GetChildrenCore()
        {
            var result = new List<AutomationPeer>();
            var panel = FindItemsHost(owner);
            if (panel is null) return result;
            var count = VisualTreeHelper.GetChildrenCount(panel);
            for (var i = 0; i < count; i++)
            {
                if (VisualTreeHelper.GetChild(panel, i) is UIElement { IsVisible: true } child)
                {
                    var peer = CreatePeerForElement(child);
                    if (peer is not null) result.Add(peer);
                }
            }
            return result;
        }

        private static Panel? FindItemsHost(DependencyObject root)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is Panel p && p.IsItemsHost) return p;
                var found = FindItemsHost(child);
                if (found is not null) return found;
            }
            return null;
        }
    }
}
