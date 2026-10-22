using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Omi.Desktop;

/// <summary>
/// The Settings page. Code here is input plumbing only: password boxes (which WPF does not bind), the file dialogs and the one
/// confirmation before a restore. Everything else is in <see cref="OwnerSettingsViewModel"/>.
/// </summary>
public partial class SettingsView : UserControl
{
    private OwnerSettingsViewModel? _hooked;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Hook();
        Loaded += (_, _) => Hook();
    }

    private OwnerSettingsViewModel? Model => (DataContext as MainViewModel)?.Owner;

    private void Hook()
    {
        if (Model is { } model && !ReferenceEquals(model, _hooked))
        {
            if (_hooked is not null)
            {
                _hooked.Saved -= ClearSecrets;
            }

            model.Saved += ClearSecrets;
            _hooked = model;
        }
    }

    private void OnSecretChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox { DataContext: SettingRow row } box)
        {
            row.NewValue = box.Password;
        }
    }

    private void ClearSecrets() => Dispatcher.Invoke(() =>
    {
        foreach (var box in Find<PasswordBox>(RowsList))
        {
            box.Clear();
        }
    });

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model)
        {
            return;
        }

        if (BackupPassword.Password.Length < Omi.Infrastructure.Runtime.OmiBackup.MinimumPasswordLength)
        {
            MessageBox.Show(Window.GetWindow(this), "Choose a backup password of 8 or more characters.", "OMI", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (BackupPassword.Password != BackupConfirm.Password)
        {
            MessageBox.Show(Window.GetWindow(this), "The two passwords are not the same.", "OMI", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save the OMI backup",
            FileName = "OMI-backup-" + System.DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            DefaultExt = Omi.Infrastructure.Runtime.OmiBackup.Extension,
            Filter = "OMI backup (*.omibackup)|*.omibackup",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            var password = BackupPassword.Password;
            BackupPassword.Clear();
            BackupConfirm.Clear();
            await model.ExportAsync(dialog.FileName, password);
        }
    }

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose an OMI backup",
            Filter = "OMI backup (*.omibackup)|*.omibackup",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        var answer = MessageBox.Show(
            Window.GetWindow(this),
            "Restore this backup?\n\nOMI's memory, personal agent, schedules, voice settings and saved keys on this PC are replaced by the backup. "
            + "What is here now is kept in a \"before-restore\" folder inside the data folder, not deleted. The OMI runtime restarts.",
            "OMI",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        var password = BackupPassword.Password;
        BackupPassword.Clear();
        BackupConfirm.Clear();
        await model.RestoreAsync(dialog.FileName, password);
    }

    private void OnOpenDataFolder(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && System.IO.Directory.Exists(model.DataDirectory))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + model.DataDirectory + "\"") { UseShellExecute = true });
        }
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var inner in Find<T>(child))
            {
                yield return inner;
            }
        }
    }
}
