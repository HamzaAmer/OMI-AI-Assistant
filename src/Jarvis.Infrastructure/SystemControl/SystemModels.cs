using System.Globalization;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.SystemControl;

public enum SystemOperation
{
    VolumeSet,
    VolumeChange,
    Mute,
    Unmute,
    BrightnessSet,
    BrightnessChange,
    WifiOn,
    WifiOff,
    BluetoothOn,
    BluetoothOff,
    ClipboardSet,
    ClipboardClear,
    Notify,
    Lock,
    Sleep,
    Hibernate,
    Restart,
    Shutdown,
}

public enum SystemRisk
{
    /// <summary>Runs without a tap, still through Policy, Audit and the runtime.</summary>
    LowRisk,

    /// <summary>Needs the owner's approval of exactly this action.</summary>
    ApprovalRequired,
}

/// <summary>
/// One typed, validated system action. It is a closed set: there is no way to express a shell command, a registry path, a WMI query or
/// any other open-ended request. The canonical text form is what the protected invocation carries and what the audit trail shows (with
/// clipboard and notification text reduced to its length).
/// </summary>
public sealed record SystemAction(SystemOperation Operation, int Amount = 0, string Text = "", string Title = "")
{
    public const int MaxClipboardCharacters = 8_000;
    public const int MaxTitleCharacters = 64;
    public const int MaxBodyCharacters = 240;

    public SystemRisk Risk => Operation switch
    {
        SystemOperation.WifiOff or SystemOperation.BluetoothOff or SystemOperation.ClipboardClear
            or SystemOperation.Sleep or SystemOperation.Hibernate or SystemOperation.Restart or SystemOperation.Shutdown => SystemRisk.ApprovalRequired,
        _ => SystemRisk.LowRisk,
    };

    /// <summary>The logical resource this action changes. Actions on the same resource take turns; different resources run side by side.</summary>
    public string ResourceKey => Operation switch
    {
        SystemOperation.VolumeSet or SystemOperation.VolumeChange or SystemOperation.Mute or SystemOperation.Unmute => "system:audio",
        SystemOperation.BrightnessSet or SystemOperation.BrightnessChange => "system:brightness",
        SystemOperation.WifiOn or SystemOperation.WifiOff => "system:wifi",
        SystemOperation.BluetoothOn or SystemOperation.BluetoothOff => "system:bluetooth",
        SystemOperation.ClipboardSet or SystemOperation.ClipboardClear => "system:clipboard",
        SystemOperation.Notify => "system:notification",
        _ => "system:power",
    };

    /// <summary>The stable text form carried by the protected invocation.</summary>
    public string Canonical => Operation switch
    {
        SystemOperation.VolumeSet => $"audio.set|{Amount.ToString(CultureInfo.InvariantCulture)}",
        SystemOperation.VolumeChange => $"audio.change|{Amount.ToString(CultureInfo.InvariantCulture)}",
        SystemOperation.Mute => "audio.mute",
        SystemOperation.Unmute => "audio.unmute",
        SystemOperation.BrightnessSet => $"brightness.set|{Amount.ToString(CultureInfo.InvariantCulture)}",
        SystemOperation.BrightnessChange => $"brightness.change|{Amount.ToString(CultureInfo.InvariantCulture)}",
        SystemOperation.WifiOn => "wifi.on",
        SystemOperation.WifiOff => "wifi.off",
        SystemOperation.BluetoothOn => "bluetooth.on",
        SystemOperation.BluetoothOff => "bluetooth.off",
        SystemOperation.ClipboardSet => "clipboard.set\n" + Text,
        SystemOperation.ClipboardClear => "clipboard.clear",
        SystemOperation.Notify => "notify\n" + Title + "\n" + Text,
        SystemOperation.Lock => "power.lock",
        SystemOperation.Sleep => "power.sleep",
        SystemOperation.Hibernate => "power.hibernate",
        SystemOperation.Restart => "power.restart",
        _ => "power.shutdown",
    };

    /// <summary>What the audit trail records: the action, and for text only its length. Clipboard and notification text never appears.</summary>
    public string AuditText => Operation switch
    {
        SystemOperation.ClipboardSet => $"clipboard.set (text of {Text.Length} characters)",
        SystemOperation.Notify => $"notify (title of {Title.Length} and body of {Text.Length} characters)",
        _ => Canonical,
    };

    /// <summary>A short plain description for approvals and messages.</summary>
    public string Describe => Operation switch
    {
        SystemOperation.VolumeSet => $"Set the volume to {Amount}%",
        SystemOperation.VolumeChange => Amount >= 0 ? $"Raise the volume by {Amount}%" : $"Lower the volume by {-Amount}%",
        SystemOperation.Mute => "Mute the volume",
        SystemOperation.Unmute => "Unmute the volume",
        SystemOperation.BrightnessSet => $"Set the brightness to {Amount}%",
        SystemOperation.BrightnessChange => Amount >= 0 ? $"Raise the brightness by {Amount}%" : $"Lower the brightness by {-Amount}%",
        SystemOperation.WifiOn => "Turn on Wi-Fi",
        SystemOperation.WifiOff => "Turn off Wi-Fi? This may disconnect remote access to JARVIS.",
        SystemOperation.BluetoothOn => "Turn on Bluetooth",
        SystemOperation.BluetoothOff => "Turn off Bluetooth? Connected devices will disconnect.",
        SystemOperation.ClipboardSet => "Copy text to the clipboard",
        SystemOperation.ClipboardClear => "Clear the clipboard?",
        SystemOperation.Notify => "Show a notification on this PC",
        SystemOperation.Lock => "Lock this PC",
        SystemOperation.Sleep => "Put this PC to sleep?",
        SystemOperation.Hibernate => "Hibernate this PC?",
        SystemOperation.Restart => "Restart this PC?",
        _ => "Shut down this PC?",
    };

    /// <summary>Parses the canonical form. Anything that is not exactly one known action with valid arguments is null.</summary>
    public static SystemAction? TryParse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var firstLine = text.IndexOf('\n');
        var head = firstLine < 0 ? text : text[..firstLine];
        var payload = firstLine < 0 ? null : text[(firstLine + 1)..];

        switch (head)
        {
            case "audio.mute" when payload is null:
                return new SystemAction(SystemOperation.Mute);
            case "audio.unmute" when payload is null:
                return new SystemAction(SystemOperation.Unmute);
            case "wifi.on" when payload is null:
                return new SystemAction(SystemOperation.WifiOn);
            case "wifi.off" when payload is null:
                return new SystemAction(SystemOperation.WifiOff);
            case "bluetooth.on" when payload is null:
                return new SystemAction(SystemOperation.BluetoothOn);
            case "bluetooth.off" when payload is null:
                return new SystemAction(SystemOperation.BluetoothOff);
            case "clipboard.clear" when payload is null:
                return new SystemAction(SystemOperation.ClipboardClear);
            case "power.lock" when payload is null:
                return new SystemAction(SystemOperation.Lock);
            case "power.sleep" when payload is null:
                return new SystemAction(SystemOperation.Sleep);
            case "power.hibernate" when payload is null:
                return new SystemAction(SystemOperation.Hibernate);
            case "power.restart" when payload is null:
                return new SystemAction(SystemOperation.Restart);
            case "power.shutdown" when payload is null:
                return new SystemAction(SystemOperation.Shutdown);
            case "clipboard.set":
                return payload is { Length: > 0 and <= MaxClipboardCharacters } clip && !clip.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
                    ? new SystemAction(SystemOperation.ClipboardSet, Text: clip)
                    : null;
            case "notify":
                var lines = payload?.Split('\n');
                return lines is [{ Length: > 0 and <= MaxTitleCharacters } title, { Length: > 0 and <= MaxBodyCharacters } body]
                       && !title.Any(char.IsControl) && !body.Any(char.IsControl)
                    ? new SystemAction(SystemOperation.Notify, Text: body, Title: title)
                    : null;
        }

        if (payload is not null)
        {
            return null;
        }

        var bar = head.IndexOf('|');
        if (bar <= 0 || !int.TryParse(head[(bar + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var amount))
        {
            return null;
        }

        return head[..bar] switch
        {
            "audio.set" when amount is >= 0 and <= 100 => new SystemAction(SystemOperation.VolumeSet, amount),
            "audio.change" when amount is >= -100 and <= 100 && amount != 0 => new SystemAction(SystemOperation.VolumeChange, amount),
            "brightness.set" when amount is >= 0 and <= 100 => new SystemAction(SystemOperation.BrightnessSet, amount),
            "brightness.change" when amount is >= -100 and <= 100 && amount != 0 => new SystemAction(SystemOperation.BrightnessChange, amount),
            _ => null,
        };
    }

    /// <summary>Builds the action a Brain tool call asks for, or null if the call is not a valid request for exactly one action.</summary>
    public static SystemAction? FromTool(string toolName, ToolArguments arguments)
    {
        switch (toolName)
        {
            case "set_volume":
            {
                var percent = arguments.GetInt("percent");
                var change = arguments.GetInt("change");
                var mute = arguments.GetString("mute");
                var given = (percent is null ? 0 : 1) + (change is null ? 0 : 1) + (string.IsNullOrEmpty(mute) ? 0 : 1);
                if (given != 1)
                {
                    return null;
                }

                if (percent is { } p)
                {
                    return TryParse($"audio.set|{p}");
                }

                if (change is { } c)
                {
                    return TryParse($"audio.change|{c}");
                }

                return mute switch { "mute" => new SystemAction(SystemOperation.Mute), "unmute" => new SystemAction(SystemOperation.Unmute), _ => null };
            }

            case "set_brightness":
            {
                var percent = arguments.GetInt("percent");
                var change = arguments.GetInt("change");
                return (percent is null) == (change is null) ? null
                    : percent is { } p ? TryParse($"brightness.set|{p}") : TryParse($"brightness.change|{change}");
            }

            case "set_radio":
                return (arguments.GetString("device"), arguments.GetString("state")) switch
                {
                    ("wifi", "on") => new SystemAction(SystemOperation.WifiOn),
                    ("wifi", "off") => new SystemAction(SystemOperation.WifiOff),
                    ("bluetooth", "on") => new SystemAction(SystemOperation.BluetoothOn),
                    ("bluetooth", "off") => new SystemAction(SystemOperation.BluetoothOff),
                    _ => null,
                };
            case "set_clipboard_text":
                return TryParse("clipboard.set\n" + arguments.GetString("text"));
            case "clear_clipboard":
                return new SystemAction(SystemOperation.ClipboardClear);
            case "show_notification":
                return TryParse("notify\n" + arguments.GetString("title") + "\n" + arguments.GetString("body"));
            case "power_action":
                return TryParse("power." + arguments.GetString("action"));
            default:
                return null;
        }
    }
}

public enum SystemResult
{
    Done,

    /// <summary>This device or Windows cannot do that (no battery, no brightness control, no radio).</summary>
    NotSupported,

    /// <summary>Windows refused (policy, permission, the user blocked it).</summary>
    Refused,

    Failed,
}

public enum PowerKind
{
    Lock,
    Sleep,
    Hibernate,
    Restart,
    Shutdown,
}

public sealed record AudioState(int Percent, bool Muted);

public sealed record BrightnessState(bool Supported, int Percent);

public sealed record BatteryState(bool Present, int Percent, bool Charging, bool OnAcPower, int? MinutesRemaining);

public sealed record RadioState(bool Supported, bool On);

public sealed record NetworkState(RadioState Wifi, string? WifiName, bool EthernetConnected, RadioState Bluetooth, bool Internet);

public enum ClipboardKind
{
    Empty,
    Text,
    Other,
}

public sealed record ClipboardContent(ClipboardKind Kind, string Text, bool Truncated);

/// <summary>
/// The Windows system, as a small fixed set of operations. A fake in tests; the real one in <see cref="WindowsSystemBackend"/>. Nothing
/// here takes a command, a path, a query or a handle.
/// </summary>
public interface ISystemBackend
{
    AudioState? GetAudio();

    SystemResult SetVolume(int percent);

    SystemResult SetMuted(bool muted);

    BrightnessState GetBrightness();

    SystemResult SetBrightness(int percent);

    BatteryState GetBattery();

    Task<NetworkState> GetNetworkAsync();

    Task<SystemResult> SetRadioAsync(bool wifi, bool on);

    /// <summary>Reads the clipboard text, at most <paramref name="maxCharacters"/>. Only ever called for an explicit owner request.</summary>
    ClipboardContent ReadClipboard(int maxCharacters);

    SystemResult WriteClipboard(string text);

    SystemResult ClearClipboard();

    SystemResult ShowNotification(string title, string body);

    bool CanHibernate { get; }

    SystemResult Power(PowerKind kind);
}
