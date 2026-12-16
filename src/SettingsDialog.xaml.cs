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

#if CONPTY_PREVIEW
    internal int TerminalPoints
    {
        get => (int)TerminalSizeSlider.Value;
        set
        {
            TerminalSizeSlider.Value = value;
            TerminalSizeLabel.Visibility = PreviewFontControls.Visibility = Visibility.Visible;
            WtInstructions.Visibility = Visibility.Collapsed;
        }
    }
#endif

    private void OnReset(object sender, RoutedEventArgs e)
    {
        SizeSlider.Value = 14;
        TerminalSizeSlider.Value = 12;
    }

    private void OnApply(object sender, RoutedEventArgs e) => DialogResult = true;
}
