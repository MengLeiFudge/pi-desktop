using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace PiDesk;

public partial class SettingsDialog : Window
{
    private readonly Action<double, int> _apply;
    private double _size;
    private int _points;
    private bool _busy;
    internal string? StagingDirectory { get; private set; }
    internal bool RebuildRequested { get; private set; }
    internal event Action? UpdatePiRequested;

    internal SettingsDialog(double size, int points, Action<double, int> apply)
    {
        _apply = apply;
        _size = size;
        _points = points;
        InitializeComponent();
        SizeSlider.Value = size;
        TerminalSizeSlider.Value = points;
        RefreshPreview();
    }

    private void OnPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Scroller == null) return;
        Appearance.Visibility = Sections.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        Migration.Visibility = Sections.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        About.Visibility = Sections.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        Scroller.ScrollToTop();
    }

    private void OnNumberChanged(object sender, TextChangedEventArgs e)
    {
        if (Apply == null || sender is not TextBox box) return;
        var slider = box == SizeNumber ? SizeSlider : TerminalSizeSlider;
        if (int.TryParse(box.Text, out var value) && value >= slider.Minimum && value <= slider.Maximum)
            slider.Value = value;
    }

    private void OnNumberLostFocus(object sender, RoutedEventArgs e)
    {
        var box = (TextBox)sender;
        var slider = box == SizeNumber ? SizeSlider : TerminalSizeSlider;
        if (int.TryParse(box.Text, out var value)) slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);
        box.Text = slider.Value.ToString();
    }

    private void OnSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Apply != null) RefreshPreview();
    }

    private void RefreshPreview()
    {
        SizeNumber.Text = SizeSlider.Value.ToString();
        TerminalNumber.Text = TerminalSizeSlider.Value.ToString();
        TerminalPreview.FontSize = TerminalSizeSlider.Value * 4 / 3;
        Apply.IsEnabled = !_busy && (_size != SizeSlider.Value || _points != TerminalSizeSlider.Value);
        Dismiss.Content = Apply.IsEnabled ? "取消" : "关闭";
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        SizeSlider.Value = 14;
        TerminalSizeSlider.Value = 12;
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        _size = SizeSlider.Value;
        _points = (int)TerminalSizeSlider.Value;
        _apply(_size, _points);
        RefreshPreview();
    }

    internal bool ConfirmRestart()
    {
        if (!Apply.IsEnabled) return true;
        var answer = MessageBox.Show(this, "重开前保存字号修改吗？", "设置", MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.Yes) OnApply(this, new RoutedEventArgs());
        return answer != MessageBoxResult.Cancel;
    }

    internal void Restart(string? stage)
    {
        StagingDirectory = stage;
        RebuildRequested = stage == null;
        DialogResult = true;
    }

    internal void SetBusy(bool busy, string message = "")
    {
        _busy = busy;
        Sections.IsEnabled = Migration.IsEnabled = Dismiss.IsEnabled = !busy;
        Notice.Text = message;
        RefreshPreview();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_busy) e.Cancel = true;
        else About.Cancel();
    }
}
