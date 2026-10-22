using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Omi.Infrastructure.Google;
using Omi.Infrastructure.Runtime;
using Omi.Shell;

namespace Omi.Desktop;

/// <summary>One key or account setting on the Settings page. A saved secret is never shown: only whether it is set, and where from.</summary>
public sealed class SettingRow(OwnerSetting setting) : Observable
{
    private string _state = string.Empty;
    private string _newValue = string.Empty;
    private bool _remove;

    public string Name { get; } = setting.Name;

    public string Label { get; } = setting.Label;

    public string Group { get; } = setting.Group;

    public bool Secret { get; } = setting.Secret;

    public bool Plain => !Secret;

    public string State
    {
        get => _state;
        set => Set(ref _state, value);
    }

    /// <summary>What the owner typed to replace the value. Empty means "keep what is there".</summary>
    public string NewValue
    {
        get => _newValue;
        set => Set(ref _newValue, value ?? string.Empty);
    }

    /// <summary>Remove the value saved in OMI (an environment variable of the same name, if any, then applies again).</summary>
    public bool Remove
    {
        get => _remove;
        set => Set(ref _remove, value);
    }
}

/// <summary>
/// The Settings page: the owner's keys and accounts (saved encrypted by <see cref="OwnerSettings"/>, applied by restarting the runtime)
/// and the encrypted backup (<see cref="OmiBackup"/>). The page never reads a saved secret back into the window.
/// </summary>
public sealed class OwnerSettingsViewModel : Observable
{
    private const string SavedHere = "Saved in OMI";
    private const string FromEnvironment = "From a Windows environment variable";
    private const string NotSet = "Not set";

    private readonly string _dataDirectory;
    private readonly Func<Task<bool>>? _restartRuntime;
    private string _status = string.Empty;
    private string _backupStatus = string.Empty;
    private string _googleStatus = string.Empty;
    private bool _googleConnected;
    private bool _busy;

    public OwnerSettingsViewModel(string dataDirectory, Func<Task<bool>>? restartRuntime)
    {
        _dataDirectory = dataDirectory;
        _restartRuntime = restartRuntime;
        foreach (var setting in OwnerSettings.Catalog.Where(s => !s.Hidden))
        {
            Rows.Add(new SettingRow(setting));
        }

        SaveCommand = new RelayCommand(_ => _ = SaveAsync(), _ => !Busy);
        CopyFromEnvironmentCommand = new RelayCommand(_ => _ = CopyFromEnvironmentAsync(), _ => !Busy);
        ConnectGoogleCommand = new RelayCommand(_ => _ = ConnectGoogleAsync(), _ => !Busy);
        DisconnectGoogleCommand = new RelayCommand(_ => _ = DisconnectGoogleAsync(), _ => !Busy && GoogleConnected);
        Refresh();
    }

    public ObservableCollection<SettingRow> Rows { get; } = [];

    public RelayCommand SaveCommand { get; }

    public RelayCommand CopyFromEnvironmentCommand { get; }

    public RelayCommand ConnectGoogleCommand { get; }

    public RelayCommand DisconnectGoogleCommand { get; }

    /// <summary>Raised after a save, so the page can clear the password boxes it owns.</summary>
    public event Action? Saved;

    public string DataDirectory => _dataDirectory;

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public string BackupStatus
    {
        get => _backupStatus;
        private set => Set(ref _backupStatus, value);
    }

    /// <summary>Whether Google is connected, and as which account (never the grant itself).</summary>
    public string GoogleStatus
    {
        get => _googleStatus;
        private set => Set(ref _googleStatus, value);
    }

    public bool GoogleConnected
    {
        get => _googleConnected;
        private set
        {
            if (Set(ref _googleConnected, value))
            {
                DisconnectGoogleCommand.Refresh();
            }
        }
    }

    public bool Busy
    {
        get => _busy;
        private set
        {
            if (Set(ref _busy, value))
            {
                SaveCommand.Refresh();
                CopyFromEnvironmentCommand.Refresh();
                ConnectGoogleCommand.Refresh();
                DisconnectGoogleCommand.Refresh();
            }
        }
    }

    /// <summary>How many keys exist only as Windows environment variables (so they are not in a backup until saved here).</summary>
    public int EnvironmentOnlyCount => Rows.Count(r => r.State == FromEnvironment);

    public void Refresh()
    {
        var saved = OwnerSettings.Load(_dataDirectory);
        foreach (var row in Rows)
        {
            row.State = saved.ContainsKey(row.Name) ? SavedHere
                : Environment.GetEnvironmentVariable(row.Name) is { Length: > 0 } ? FromEnvironment
                : NotSet;
            row.NewValue = string.Empty;
            row.Remove = false;
        }

        Raise(nameof(EnvironmentOnlyCount));
        RefreshGoogle(saved);
    }

    public async Task SaveAsync()
    {
        var values = new Dictionary<string, string>(OwnerSettings.Load(_dataDirectory));
        foreach (var row in Rows)
        {
            var typed = row.NewValue.Trim();
            if (row.Remove)
            {
                values.Remove(row.Name);
            }
            else if (typed.Length > 0)
            {
                if (!OwnerSettings.IsValidValue(typed))
                {
                    Status = row.Label + ": that value is not valid.";
                    return;
                }

                values[row.Name] = typed;
            }
        }

        await StoreAndApplyAsync(values, "Saved");
    }

    /// <summary>
    /// Copies the keys that today live only in Windows environment variables into OMI's own encrypted settings, so they are part of a
    /// backup and work on a PC without those variables. Values are read from this process's environment and never shown.
    /// </summary>
    public async Task CopyFromEnvironmentAsync()
    {
        var values = new Dictionary<string, string>(OwnerSettings.Load(_dataDirectory));
        var copied = 0;
        foreach (var setting in OwnerSettings.Catalog.Where(s => !s.Hidden))
        {
            if (!values.ContainsKey(setting.Name) && Environment.GetEnvironmentVariable(setting.Name) is { } value && OwnerSettings.IsValidValue(value))
            {
                values[setting.Name] = value;
                copied++;
            }
        }

        if (copied == 0)
        {
            Status = "There is nothing to copy: no key is set only as a Windows environment variable.";
            return;
        }

        await StoreAndApplyAsync(values, $"Copied {copied} from Windows");
    }

    private async Task StoreAndApplyAsync(Dictionary<string, string> values, string done)
    {
        Busy = true;
        try
        {
            await Task.Run(() => OwnerSettings.Save(_dataDirectory, values));
            Saved?.Invoke();
            Refresh();
            if (_restartRuntime is null)
            {
                Status = done + ". Restart OMI to use them.";
                return;
            }

            Status = done + ". Restarting the OMI runtime so it uses them…";
            Status = await _restartRuntime() ? done + " and applied." : done + ". Restart OMI to use them.";
        }
        catch (Exception failure) when (failure is System.IO.IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Status = "Could not save: " + failure.GetType().Name;
        }
        finally
        {
            Busy = false;
        }
    }

    // ------------------------------------------------------------------ Google

    private void RefreshGoogle(IReadOnlyDictionary<string, string> saved)
    {
        GoogleConnected = saved.ContainsKey(GoogleSettings.RefreshToken);
        if (GoogleConnected)
        {
            var granted = saved.GetValueOrDefault(GoogleSettings.GrantedScopes)?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? GoogleSettings.Scopes;
            var allowed = new List<string>();
            if (granted.Contains(GoogleSettings.CalendarScope))
            {
                allowed.Add("calendar");
            }

            if (granted.Contains(GoogleSettings.MailReadScope))
            {
                allowed.Add("reading mail");
            }

            if (granted.Contains(GoogleSettings.MailSendScope))
            {
                allowed.Add("sending mail (always with your approval)");
            }

            GoogleStatus = "Connected: " + saved.GetValueOrDefault(GoogleSettings.Account, "your Google account")
                + (allowed.Count == 0 ? "." : ". Allowed: " + string.Join(", ", allowed) + ".");
        }
        else
        {
            GoogleStatus = GoogleCredentials.Load(_dataDirectory, Environment.GetEnvironmentVariable) is null
                ? "Not connected. First save your Google client ID and secret above (steps below), then press Connect Google."
                : "Not connected. Press Connect Google and agree in your browser.";
        }
    }

    /// <summary>
    /// Connects the owner's Google account: the consent page opens in the browser and comes back to OMI on this PC. The grant is saved
    /// encrypted with the other settings; the runtime reads it on its next Google request, so nothing restarts.
    /// </summary>
    public async Task ConnectGoogleAsync()
    {
        if (GoogleCredentials.Load(_dataDirectory, Environment.GetEnvironmentVariable) is not { } credentials)
        {
            GoogleStatus = "Save your Google client ID and secret above first, then press Connect Google.";
            return;
        }

        Busy = true;
        GoogleStatus = "Waiting for Google in your browser (sign in and allow OMI; up to 5 minutes)…";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var connection = await GoogleConnect.ConnectAsync(
                credentials.ClientId, credentials.ClientSecret, http, OpenBrowser, GoogleConnect.DefaultTimeout, CancellationToken.None);
            var values = new Dictionary<string, string>(OwnerSettings.Load(_dataDirectory))
            {
                [GoogleSettings.RefreshToken] = connection.RefreshToken,
                [GoogleSettings.GrantedScopes] = connection.Scopes,
            };
            if (connection.Account is { Length: > 0 } account)
            {
                values[GoogleSettings.Account] = account;
            }
            else
            {
                values.Remove(GoogleSettings.Account);
            }

            await Task.Run(() => OwnerSettings.Save(_dataDirectory, values));
            Refresh();
        }
        catch (GoogleException failure)
        {
            GoogleStatus = failure.Message;
        }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or System.IO.IOException or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException or System.Net.Sockets.SocketException)
        {
            GoogleStatus = "Could not connect Google: " + failure.GetType().Name;
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>Forgets the Google grant here and asks Google to end it (if Google cannot be reached, it is still forgotten here).</summary>
    public async Task DisconnectGoogleAsync()
    {
        Busy = true;
        try
        {
            var values = new Dictionary<string, string>(OwnerSettings.Load(_dataDirectory));
            var revoked = true;
            if (values.TryGetValue(GoogleSettings.RefreshToken, out var grant))
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                revoked = await GoogleConnect.RevokeAsync(grant, http, CancellationToken.None);
            }

            values.Remove(GoogleSettings.RefreshToken);
            values.Remove(GoogleSettings.Account);
            values.Remove(GoogleSettings.GrantedScopes);
            await Task.Run(() => OwnerSettings.Save(_dataDirectory, values));
            Refresh();
            GoogleStatus = revoked
                ? "Disconnected. OMI no longer has access to your Google account."
                : "Disconnected here. Google could not be reached to end the access: remove OMI under \"Third-party apps\" in your Google account.";
        }
        catch (Exception failure) when (failure is System.IO.IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            GoogleStatus = "Could not disconnect: " + failure.GetType().Name;
        }
        finally
        {
            Busy = false;
        }
    }

    private static void OpenBrowser(Uri page) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });

    // ------------------------------------------------------------------ backup

    public async Task ExportAsync(string path, string password)
    {
        Busy = true;
        BackupStatus = "Making the backup…";
        try
        {
            await Task.Run(() => OmiBackup.Export(_dataDirectory, password, path));
            BackupStatus = "Backup saved: " + System.IO.Path.GetFileName(path)
                + (EnvironmentOnlyCount > 0 ? $". Note: {EnvironmentOnlyCount} key(s) exist only as Windows environment variables and are not in it; use \"Copy keys from Windows\" first." : ".");
        }
        catch (BackupException failure)
        {
            BackupStatus = failure.Message;
        }
        catch (Exception failure) when (failure is System.IO.IOException or UnauthorizedAccessException)
        {
            BackupStatus = "Could not write the backup: " + failure.GetType().Name;
        }
        finally
        {
            Busy = false;
        }
    }

    public async Task RestoreAsync(string path, string password)
    {
        Busy = true;
        BackupStatus = "Checking the backup…";
        try
        {
            await Task.Run(() => OmiBackup.StageRestore(_dataDirectory, password, path));
            if (_restartRuntime is null)
            {
                BackupStatus = "The backup is ready. Restart OMI to apply it.";
                return;
            }

            BackupStatus = "Restarting the OMI runtime to apply the backup…";
            BackupStatus = await _restartRuntime()
                ? "Restored. Your previous files are kept in a \"before-restore\" folder in the data folder."
                : "The backup is ready. Restart OMI to apply it.";
            Refresh();
        }
        catch (BackupException failure)
        {
            BackupStatus = failure.Message;
        }
        catch (Exception failure) when (failure is System.IO.IOException or UnauthorizedAccessException)
        {
            BackupStatus = "Could not read the backup: " + failure.GetType().Name;
        }
        finally
        {
            Busy = false;
        }
    }
}
