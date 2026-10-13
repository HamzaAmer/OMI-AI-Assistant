using System;
using System.Windows;
using Jarvis.Shell;
using Microsoft.Win32;

namespace Jarvis.Desktop;

/// <summary>The window's view-model: the shell core, the composer and the few preferences. It holds no runtime logic.</summary>
public sealed class MainViewModel : Observable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "JARVIS";

    private readonly ShellSettingsStore _store;
    private ShellSettings _settings;
    private bool _settingsOpen;

    public MainViewModel(ShellCore core, ShellSettingsStore store)
    {
        Core = core;
        _store = store;
        _settings = store.Load();
        Composer = new ComposerViewModel(core);
    }

    public ShellCore Core { get; }

    public ComposerViewModel Composer { get; }

    public ShellSettings Settings => _settings;

    public bool SettingsOpen
    {
        get => _settingsOpen;
        set => Set(ref _settingsOpen, value);
    }

    public bool MinimizeToTray
    {
        get => _settings.MinimizeToTray;
        set => Update(_settings with { MinimizeToTray = value }, nameof(MinimizeToTray));
    }

    public bool ReducedMotion
    {
        get => _settings.ReducedMotion;
        set => Update(_settings with { ReducedMotion = value }, nameof(ReducedMotion));
    }

    public bool ShowTelegramStatus
    {
        get => _settings.ShowTelegramStatus;
        set => Update(_settings with { ShowTelegramStatus = value }, nameof(ShowTelegramStatus));
    }

    public bool StartAtLogin
    {
        get => _settings.StartAtLogin;
        set
        {
            if (Update(_settings with { StartAtLogin = value }, nameof(StartAtLogin)))
            {
                ApplyStartAtLogin(value);
            }
        }
    }

    /// <summary>"auto", "ar" or "en". It decides the direction of the window chrome; each message still follows its own text.</summary>
    public string Language
    {
        get => _settings.Language;
        set
        {
            if (Update(_settings with { Language = value }, nameof(Language)))
            {
                Raise(nameof(ChromeFlowDirection));
            }
        }
    }

    // The layout is mirrored only when the owner asks for Arabic. Messages always follow their own text direction.
    public FlowDirection ChromeFlowDirection => Language == "ar" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    public void SaveWindow(double left, double top, double width, double height, bool maximized)
    {
        _settings = _settings with { Left = left, Top = top, Width = width, Height = height, Maximized = maximized };
        _store.Save(_settings);
    }

    private bool Update(ShellSettings next, string property)
    {
        if (next == _settings)
        {
            return false;
        }

        _settings = next;
        _store.Save(_settings);
        Raise(property);
        return true;
    }

    private static void ApplyStartAtLogin(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null)
            {
                return;
            }

            if (enabled)
            {
                key.SetValue(RunName, "\"" + Environment.ProcessPath + "\" --minimized");
            }
            else
            {
                key.DeleteValue(RunName, throwOnMissingValue: false);
            }
        }
        catch (Exception failure) when (failure is UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The preference is stored; the system just would not take it.
        }
    }
}
