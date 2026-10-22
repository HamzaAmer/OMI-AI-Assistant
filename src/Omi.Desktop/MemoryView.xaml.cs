using System.Windows;
using System.Windows.Controls;

namespace Omi.Desktop;

public partial class MemoryView : UserControl
{
    public MemoryView()
    {
        InitializeComponent();
    }

    // The file picker is view plumbing; reading and validating the profile is the shell core's job (it shows a preview before anything is saved).
    private void OnImportProfile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Import a memory profile", Filter = "JSON profile (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true && DataContext is MainViewModel model)
        {
            model.Core.PrepareImport(dialog.FileName);
        }
    }
}