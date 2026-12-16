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

    private void OnReset(object sender, RoutedEventArgs e) => SizeSlider.Value = 14;

    private void OnApply(object sender, RoutedEventArgs e) => DialogResult = true;
}
