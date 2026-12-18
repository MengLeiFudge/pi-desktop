using System.Windows;

namespace PiDesk;

public partial class SettingsDialog : Window
{
    public SettingsDialog(double currentSize)
    {
        InitializeComponent();
        SizeSlider.Value = currentSize;
    }

    public double SelectedSize => SizeSlider.Value;

    internal int TerminalPoints
    {
        get => (int)TerminalSizeSlider.Value;
        set => TerminalSizeSlider.Value = value;
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        SizeSlider.Value = 14;
        TerminalSizeSlider.Value = 12;
    }

    private void OnApply(object sender, RoutedEventArgs e) => DialogResult = true;
}
