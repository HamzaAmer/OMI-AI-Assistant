using Jarvis.Brain;
using Jarvis.Infrastructure.SystemControl;

namespace Jarvis.Infrastructure.Windows;

/// <summary>
/// The Windows system tools. Reads are direct and compact. Every change is handed to the protected executor with the exact typed
/// call: nothing here touches the system. The class of each change (low-risk or approval) comes from the typed action itself, and the
/// checks that run first (does this device support it?) change nothing and fail with a plain sentence, so the owner is never asked to
/// approve something that cannot work. Descriptions are kept short because they travel with every model request.
/// </summary>
public static class SystemTools
{
    public const string GetSystemControls = "get_system_controls";
    public const string GetClipboardText = "get_clipboard_text";
    public const string SetVolume = "set_volume";
    public const string SetBrightness = "set_brightness";
    public const string SetRadio = "set_radio";
    public const string SetClipboardText = "set_clipboard_text";
    public const string ClearClipboard = "clear_clipboard";
    public const string ShowNotification = "show_notification";
    public const string PowerAction = "power_action";

    /// <summary>The most clipboard text returned to the model in one read.</summary>
    public const int MaxClipboardRead = 4_000;

    public static IEnumerable<ToolDefinition> Create(ISystemBackend system, IReversibleActionExecutor actions)
    {
        yield return new ToolDefinition(
            GetSystemControls,
            "This PC's volume and mute, brightness, battery and power, Wi-Fi (and network name), Bluetooth, Ethernet and internet state.",
            [],
            ToolSafety.ReadOnlySafe,
            async (_, _) =>
            {
                var audio = system.GetAudio();
                var light = system.GetBrightness();
                var battery = system.GetBattery();
                var network = await system.GetNetworkAsync();
                return ToolResult.Ok(new
                {
                    volume = audio is null ? null : new { percent = audio.Percent, muted = audio.Muted },
                    brightness = light.Supported ? new { percent = light.Percent } : null,
                    brightnessSupported = light.Supported,
                    battery = battery.Present
                        ? new { percent = battery.Percent, charging = battery.Charging, onAcPower = battery.OnAcPower, minutesRemaining = battery.MinutesRemaining }
                        : null,
                    onAcPower = battery.OnAcPower,
                    wifi = network.Wifi.Supported ? new { on = network.Wifi.On, network = network.WifiName } : null,
                    bluetooth = network.Bluetooth.Supported ? new { on = network.Bluetooth.On } : null,
                    ethernetConnected = network.EthernetConnected,
                    internet = network.Internet,
                });
            },
            _ => "Read the system controls");

        yield return new ToolDefinition(
            GetClipboardText,
            "Read the clipboard text. Only when the owner explicitly asks what is on the clipboard; never proactively.",
            [],
            ToolSafety.ReadOnlySafe,
            (_, _) =>
            {
                var content = system.ReadClipboard(MaxClipboardRead);
                return Task.FromResult(content.Kind switch
                {
                    ClipboardKind.Text => ToolResult.Ok(new { kind = "text", text = content.Text, truncated = content.Truncated }),
                    ClipboardKind.Other => ToolResult.Ok(new { kind = "other", note = "The clipboard holds something that is not text." }),
                    _ => ToolResult.Ok(new { kind = "empty", note = "The clipboard is empty." }),
                });
            },
            _ => "Read the clipboard");

        yield return Change(
            SetVolume,
            "Set this PC's master volume: percent (0-100), or change (-100..100), or mute ('mute'/'unmute'). One of them. No approval needed.",
            [new ToolParameter("percent", "0 to 100.", ToolParameterKind.Integer, false, Min: 0, Max: 100),
                new ToolParameter("change", "Relative change, -100 to 100.", ToolParameterKind.Integer, false, Min: -100, Max: 100),
                new ToolParameter("mute", "mute or unmute.", ToolParameterKind.String, false, 8)],
            system, actions,
            action => action.Operation is SystemOperation.VolumeSet or SystemOperation.VolumeChange or SystemOperation.Mute or SystemOperation.Unmute,
            "Give exactly one of percent, change or mute.",
            (_, _) => Task.FromResult(system.GetAudio() is null ? ToolResult.Error("ما قدرتش أوصل لصوت الجهاز.") : null));

        yield return Change(
            SetBrightness,
            "Set the screen brightness: percent (0-100) or change (-100..100). One of them. Not every PC supports it.",
            [new ToolParameter("percent", "0 to 100.", ToolParameterKind.Integer, false, Min: 0, Max: 100),
                new ToolParameter("change", "Relative change, -100 to 100.", ToolParameterKind.Integer, false, Min: -100, Max: 100)],
            system, actions,
            action => action.Operation is SystemOperation.BrightnessSet or SystemOperation.BrightnessChange,
            "Give exactly one of percent or change.",
            (_, _) => Task.FromResult(system.GetBrightness().Supported ? null : ToolResult.Error("هذا الجهاز لا يدعم التحكم في السطوع من JARVIS.")));

        yield return Change(
            SetRadio,
            "Turn Wi-Fi or Bluetooth on or off (device 'wifi'/'bluetooth', state 'on'/'off'). Turning on needs no approval; turning off asks the owner.",
            [new ToolParameter("device", "wifi or bluetooth.", ToolParameterKind.String, true, 10),
                new ToolParameter("state", "on or off.", ToolParameterKind.String, true, 4)],
            system, actions,
            action => action.Operation is SystemOperation.WifiOn or SystemOperation.WifiOff or SystemOperation.BluetoothOn or SystemOperation.BluetoothOff,
            "device must be wifi or bluetooth and state must be on or off.",
            async (args, _) =>
            {
                var network = await system.GetNetworkAsync();
                var wifi = args.GetString("device") == "wifi";
                return (wifi ? network.Wifi : network.Bluetooth).Supported
                    ? null
                    : ToolResult.Error(wifi ? "ما قدرتش نغير حالة Wi-Fi على هذا الجهاز." : "ما قدرتش نغير حالة Bluetooth على هذا الجهاز.");
            });

        yield return Change(
            SetClipboardText,
            "Put the given text on the clipboard (text is only copied, never run). No approval needed.",
            [new ToolParameter("text", "The text to copy.", ToolParameterKind.String, true, SystemAction.MaxClipboardCharacters)],
            system, actions,
            action => action.Operation == SystemOperation.ClipboardSet,
            "The text is empty or too long.",
            null);

        yield return Change(
            ClearClipboard,
            "Empty the clipboard. Needs the owner's approval.",
            [],
            system, actions,
            action => action.Operation == SystemOperation.ClipboardClear,
            "Not a valid request.",
            null);

        yield return Change(
            ShowNotification,
            "Show a short local notification on this PC now (title, body). Not a scheduler.",
            [new ToolParameter("title", "Short title.", ToolParameterKind.String, true, SystemAction.MaxTitleCharacters),
                new ToolParameter("body", "Short text.", ToolParameterKind.String, true, SystemAction.MaxBodyCharacters)],
            system, actions,
            action => action.Operation == SystemOperation.Notify,
            "The title and body must be short single lines.",
            null);

        yield return Change(
            PowerAction,
            "Lock, sleep, hibernate, restart or shutdown this PC (action). Lock needs no approval; the others ask the owner and never force anything closed.",
            [new ToolParameter("action", "lock, sleep, hibernate, restart or shutdown.", ToolParameterKind.String, true, 10)],
            system, actions,
            action => action.Operation is SystemOperation.Lock or SystemOperation.Sleep or SystemOperation.Hibernate or SystemOperation.Restart or SystemOperation.Shutdown,
            "action must be lock, sleep, hibernate, restart or shutdown.",
            (args, _) => Task.FromResult(args.GetString("action") == "hibernate" && !system.CanHibernate
                ? ToolResult.Error("السبات غير مفعّل على هذا الجهاز.")
                : null));
    }

    private static ToolDefinition Change(
        string name,
        string description,
        IReadOnlyList<ToolParameter> parameters,
        ISystemBackend system,
        IReversibleActionExecutor actions,
        Func<SystemAction, bool> isRightKind,
        string invalid,
        Func<ToolArguments, CancellationToken, Task<ToolResult?>>? supported) =>
        new(
            name,
            description,
            parameters,
            ToolSafety.ReversibleAction,
            (args, ct) => actions.ExecuteAsync(name, args, ct),
            args => DescribeFor(name, args, system),
            async (args, ct) =>
            {
                if (SystemAction.FromTool(name, args) is not { } action || !isRightKind(action))
                {
                    return ToolResult.Error(invalid);
                }

                return supported is null ? null : await supported(args, ct);
            },
            args => SystemAction.FromTool(name, args) is { Risk: SystemRisk.LowRisk } ? ToolSafety.LowRiskAction : ToolSafety.ReversibleAction);

    private static string DescribeFor(string tool, ToolArguments args, ISystemBackend system)
    {
        if (SystemAction.FromTool(tool, args) is not { } action)
        {
            return "Change a system setting";
        }

        // Turning Wi-Fi off can cut JARVIS itself off: say so when it is the only connection.
        if (action.Operation == SystemOperation.WifiOff)
        {
            try
            {
                var network = system.GetNetworkAsync().GetAwaiter().GetResult();
                if (network.Internet && !network.EthernetConnected)
                {
                    return action.Describe + " Wi-Fi is the only active connection, so JARVIS (and Telegram) will go offline.";
                }
            }
            catch (Exception failure) when (failure is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
            }
        }

        return action.Describe;
    }
}
