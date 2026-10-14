using System;
using System.Windows;
using Jarvis.Shell;

namespace Jarvis.Desktop;

/// <summary>The window's view-model: the shell core, the composer and the few preferences. It holds no runtime logic.</summary>
public sealed class MainViewModel : Observable
{
    private readonly ShellSettingsStore _store;
    private readonly RemoteRuntime? _runtime;
    private readonly string? _runtimePath;
    private readonly StartupRegistration _startup = new();
    private ShellSettings _settings;
    private bool _settingsOpen;

    public MainViewModel(ShellCore core, ShellSettingsStore store, RemoteRuntime? runtime = null, string? runtimePath = null)
    {
        Core = core;
        _store = store;
        _runtime = runtime;
        _runtimePath = runtimePath;
        _settings = store.Load();
        Composer = new ComposerViewModel(core);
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

    /// <summary>Start the JARVIS runtime (no window) when Windows starts, so Telegram and background commands are always available.</summary>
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
