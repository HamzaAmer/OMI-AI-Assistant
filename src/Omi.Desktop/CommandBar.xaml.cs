using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Omi.Desktop;

/// <summary>The command bar. The code here is input plumbing only: the Enter key and the file picker.</summary>
public partial class CommandBar : UserControl
{
    public CommandBar()
    {
        InitializeComponent();
    }

    private MainViewModel? Model => DataContext as MainViewModel;

    public void FocusInput() => ComposerBox.Focus();

    private void OnComposerKeyDown(object sender, KeyEventArgs e)
    {
        // Enter sends; Shift+Enter is a new line. Typed text can never answer an approval: only the card buttons can.
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0 && Model is { } model)
        {
            e.Handled = true;
            if (model.Composer.CanSend)
            {
                model.Composer.Send();
            }
        }
    }

    private void OnAttach(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Attach a file", CheckFileExists = true, Multiselect = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true && Model is { } model)
        {
            foreach (var path in dialog.FileNames)
            {
                model.Composer.Attach(path);
            }
        }
    }

    private void OnDetach(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is string path && Model is { } model)
        {
            model.Composer.Detach(path);
        }
    }
}
