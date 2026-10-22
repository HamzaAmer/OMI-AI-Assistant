using System;
using System.Windows;
using Omi.Shell;

namespace Omi.Desktop;

/// <summary>The window's view-model: the shell core, the composer and the few preferences. It holds no runtime logic.</summary>
public sealed class MainViewModel : Observable
{
    private readonly ShellSettingsStore _store;
    private readonly RemoteRuntime? _runtime;
    private readonly string? _runtimePath;
    private readonly StartupRegistration _startup = new();
    private ShellSettings _settings;
    private bool _settingsOpen;
    private bool _visualsPaused;

    public MainViewModel(ShellCore core, ShellSettingsStore store, RemoteRuntime? runtime = null, string? runtimePath = null, string? dataDirectory = null)
    {
        Core = core;
        _store = store;
        _runtime = runtime;
        _runtimePath = runtimePath;
        _settings = store.Load();
        Composer = new ComposerViewModel(core);
        Center = new CommandCenterViewModel(core);
        Actions = new DesktopActions(core);
        Owner = new OwnerSettingsViewModel(
            dataDirectory ?? Omi.Infrastructure.Runtime.LocalRuntime.DefaultDataDirectory(Environment.GetEnvironmentVariable),
            runtime is null ? null : runtime.RestartRuntimeAsync);
        if (runtime is not null)
        {
            runtime.LinkChanged += _ => Raise(nameof(RuntimeSummary));
            runtime.TelegramChanged += _ => Raise(nameof(RuntimeSummary));
        }
    }

    /// <summary>One plain line: is the runtime reachable, and is Telegram connected. Used by the tray and the status line.</summary>
    public string RuntimeSummary => _runtime is null
        ? "Runtime: embedded"
        : $"Runtime: {_runtime.Link}" + (_runtime.Link == RuntimeLink.Connected ? $" · Telegram: {Core.Telegram}" : string.Empty);

    public string? RuntimePath => _runtimePath;

    public ShellCore Core { get; }

    public ComposerViewModel Composer { get; }

    /// <summary>Re-registers a start-at-login entry made under the previous product name so it starts this program (once, at startup).</summary>
    public void MigrateLegacyStartup()
    {
        _startup.MigrateLegacy(StartupRegistration.LegacyDesktopName, StartupRegistration.DesktopName, Environment.ProcessPath is { } exe ? "\"" + exe + "\" --minimized" : null);
        _startup.MigrateLegacy(StartupRegistration.LegacyRuntimeName, StartupRegistration.RuntimeName, _runtimePath is not null ? "\"" + _runtimePath + "\"" : null);
    }

    /// <summary>The command-center screen state: module, core status, approvals, telemetry, personal context.</summary>
    public CommandCenterViewModel Center { get; }

    public DesktopActions Actions { get; }

    /// <summary>The Settings page: keys and accounts, backup and restore.</summary>
    public OwnerSettingsViewModel Owner { get; }

    /// <summary>True while the window is hidden or minimized: animated visuals stop and the clock stops ticking.</summary>
    public bool VisualsPaused
    {
        get => _visualsPaused;
        set => Set(ref _visualsPaused, value);
    }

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

    /// <summary>Open the Desktop window when Windows starts (the runtime has its own setting).</summary>
    public bool StartAtLogin
    {
        get => _settings.StartAtLogin;
        set
        {
            if (Update(_settings with { StartAtLogin = value }, nameof(StartAtLogin)))
            {
                _startup.Set(StartupRegistration.DesktopName, value && Environment.ProcessPath is { } exe ? "\"" + exe + "\" --minimized" : null);
            }
        }
    }

    /// <summary>Start the OMI runtime (no window) when Windows starts, so Telegram and background commands are always available.</summary>
    public bool StartRuntimeAtLogin
    {
        get => _settings.StartRuntimeAtLogin;
        set
        {
            if (Update(_settings with { StartRuntimeAtLogin = value }, nameof(StartRuntimeAtLogin)))
            {
                _startup.Set(StartupRegistration.RuntimeName, value && _runtimePath is not null ? "\"" + _runtimePath + "\"" : null);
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
}
