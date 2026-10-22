using System.Windows.Controls;

namespace Omi.Desktop;

public partial class TopStatusBar : UserControl
{
    public TopStatusBar()
    {
        InitializeComponent();
    }

    // The quick settings close when the full Settings page opens.
    private void OnOpenSettings(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
        {
            model.SettingsOpen = false;
        }
    }
}
