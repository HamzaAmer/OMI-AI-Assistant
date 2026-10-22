using System;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Omi.Shell;

namespace Omi.Desktop;

/// <summary>
/// The buttons on result cards, application rows and voice controls, as commands. Views bind to them; none of them runs a capability
/// itself: file and window actions go through the shell's protected quick actions, voice through the runtime's voice control.
/// </summary>
public sealed class DesktopActions
{
    private readonly ShellCore _core;

    public DesktopActions(ShellCore core)
    {
        _core = core;
        OpenFolder = new RelayCommand(p => _ = FileAction(p, "folder"));
        Reveal = new RelayCommand(p => _ = FileAction(p, "reveal"));
        CopyPath = new RelayCommand(CopyFilePath);
        OpenImage = new RelayCommand(p => _ = OpenScreenshot(p));
        CancelCommand = new RelayCommand(p => (p as CommandViewModel)?.Cancel());
        AppFocus = new RelayCommand(p => _ = AppAction(p, "focus_window"));
        AppMinimize = new RelayCommand(p => _ = AppAction(p, "minimize_window"));
        AppMaximize = new RelayCommand(p => _ = AppAction(p, "maximize_window"));
        VoiceToggle = new RelayCommand(_ => _core.VoiceCommand(_core.VoiceEnabled ? "disable" : "enable"));
        VoiceMute = new RelayCommand(_ => _core.VoiceCommand(_core.VoiceMuted ? "unmute" : "mute"));
        VoiceStop = new RelayCommand(_ => _core.VoiceCommand("stop-speaking"));
        VoiceSleep = new RelayCommand(_ => _core.VoiceCommand(_core.VoiceSleeping ? "wake" : "sleep"));
    }

    public RelayCommand OpenFolder { get; }

    public RelayCommand Reveal { get; }

    public RelayCommand CopyPath { get; }

    public RelayCommand OpenImage { get; }

    public RelayCommand CancelCommand { get; }

    public RelayCommand AppFocus { get; }

    public RelayCommand AppMinimize { get; }

    public RelayCommand AppMaximize { get; }

    public RelayCommand VoiceToggle { get; }

    public RelayCommand VoiceMute { get; }

    public RelayCommand VoiceStop { get; }

    public RelayCommand VoiceSleep { get; }

    private async Task FileAction(object? parameter, string how)
    {
        if (parameter is FileResultItem file)
        {
            await _core.RunQuickActionAsync("fs_open", JsonSerializer.Serialize(new { path = file.FullPath, how }));
        }
    }

    private static void CopyFilePath(object? parameter)
    {
        if (parameter is not FileResultItem file)
        {
            return;
        }

        try
        {
            Clipboard.SetText(file.FullPath);
        }
        catch (COMException)
        {
            // The clipboard was busy; the owner can press it again.
        }
    }

    private async Task OpenScreenshot(object? parameter)
    {
        if (parameter is CommandViewModel { ScreenshotPath: { } path })
        {
            await _core.RunQuickActionAsync("fs_open", JsonSerializer.Serialize(new { path, how = "open" }));
        }
    }

    private async Task AppAction(object? parameter, string tool)
    {
        if (parameter is AppItem app)
        {
            await _core.RunQuickActionAsync(tool, JsonSerializer.Serialize(new { target = app.WindowId }));
        }
    }
}
