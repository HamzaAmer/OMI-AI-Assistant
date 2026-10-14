using System.Text.RegularExpressions;
using Jarvis.Application.Ports;
using Jarvis.Brain;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Control;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.SystemControl;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Runtime;

public enum LocalCapabilityKind
{
    /// <summary>Open an ordinary installed application from the trusted catalog. Low-risk: policy grants it without an owner tap.</summary>
    OpenInstalledApplication,

    /// <summary>Close a running application by force. Always needs the owner's approval.</summary>
    TerminateProcess,

    /// <summary>Bring a validated window to the front. Low-risk.</summary>
    FocusWindow,

    MinimizeWindow,

    MaximizeWindow,

    RestoreWindow,

    /// <summary>Ask one window to close the normal way. Needs the owner's approval; never forced.</summary>
    CloseWindow,

    /// <summary>Ask every window of one application (with an approved count) to close the normal way. Needs the owner's approval.</summary>
    CloseAllWindows,

    /// <summary>Operate one accessible control. Its class (low-risk, approval, deny) is decided from the control itself.</summary>
    InvokeUiElement,

    /// <summary>Set the text of one accessible field. Its class is decided from the field itself.</summary>
    SetUiText,

    /// <summary>Scroll one accessible view (or bring one element into view). Low-risk unless the view is a terminal.</summary>
    ScrollUi,

    /// <summary>Set one range control (a slider) to a percentage of its own range. Its class is decided from the control itself.</summary>
    SetUiRange,

    /// <summary>One typed Windows system action (volume, brightness, radios, clipboard, notification, power). Its class is decided from the action.</summary>
    SystemControl,

    /// <summary>One typed filesystem, archive, Recycle Bin, screenshot or file-delivery action with concrete resolved paths. Its class is decided from the action.</summary>
    ComputerControl,

    /// <summary>One typed browser, software, media, audio, display, network, download or input action (Control Expansion). Its class is decided from the action and its live target.</summary>
    ControlExpansion,
}

public static class LocalCapabilityKindExtensions
{
    /// <summary>Kinds whose class is fixed: low-risk by standing policy.</summary>
    public static bool IsAlwaysLowRisk(this LocalCapabilityKind kind) =>
        kind is LocalCapabilityKind.OpenInstalledApplication or LocalCapabilityKind.FocusWindow or LocalCapabilityKind.MinimizeWindow
            or LocalCapabilityKind.MaximizeWindow or LocalCapabilityKind.RestoreWindow;

    /// <summary>Kinds whose class is fixed: always the owner's approval.</summary>
    public static bool AlwaysNeedsOwner(this LocalCapabilityKind kind) =>
        kind is LocalCapabilityKind.TerminateProcess or LocalCapabilityKind.CloseWindow or LocalCapabilityKind.CloseAllWindows;

    /// <summary>Kinds whose class depends on the exact control.</summary>
    public static bool IsContextClassified(this LocalCapabilityKind kind) =>
        kind is LocalCapabilityKind.InvokeUiElement or LocalCapabilityKind.SetUiText or LocalCapabilityKind.ScrollUi or LocalCapabilityKind.SetUiRange
            or LocalCapabilityKind.SystemControl or LocalCapabilityKind.ComputerControl or LocalCapabilityKind.ControlExpansion;

    /// <summary>Whether the fixed class of this kind is low-risk (false for owner-only and for context-classified kinds).</summary>
    public static bool IsLowRisk(this LocalCapabilityKind kind) => kind.IsAlwaysLowRisk();
}

/// <summary>
/// The immutable protected capability invocation of an Operation: which capability, on which validated target. The target is never
/// a native handle, a path, a command or a coordinate: it is a trusted catalog application id, an opaque window id, an opaque
/// element id (plus the text for a text entry), an application name with an approved window count, or a plain process name. The
/// Application treats it as an opaque reference and only this local adapter layer reads it. Value-compared, so the same intent is
/// always the same invocation.
/// </summary>
public sealed partial class LocalCapabilityInvocation : CapabilityInvocationReference, IEquatable<LocalCapabilityInvocation>
{
    public const int MaxTextLength = 300;

    private LocalCapabilityInvocation(LocalCapabilityKind kind, string name)
    {
        Kind = kind;
        Name = name;
    }

    public LocalCapabilityKind Kind { get; }

    /// <summary>The target: an application id, window id, element id (with text), "application|count", or a process name.</summary>
    public string Name { get; }

    /// <summary>A readable name for messages only. Not part of the invocation's identity.</summary>
    public string? DisplayName { get; private init; }

    public string Describe => $"{Kind}:{AuditTarget}";

    public string Readable => DisplayName ?? Name;

    /// <summary>What the audit trail records as the target. Typed text is reduced to its length.</summary>
    public string AuditTarget => Kind == LocalCapabilityKind.ComputerControl ? ComputerAction.TryParse(Name)?.AuditText ?? "computer action"
        : Kind == LocalCapabilityKind.SystemControl ? SystemAction.TryParse(Name)?.AuditText ?? "system action"
        : Kind == LocalCapabilityKind.ControlExpansion ? ControlAction.TryParse(Name)?.AuditText ?? "control action"
        : Kind == LocalCapabilityKind.SetUiText ? $"{ElementPart} (text of {TextPart.Length} characters)"
        : HasPayload ? $"{ElementPart} ({TextPart})" : Name;

    /// <summary>Kinds whose name is an element id and a payload separated by a line break.</summary>
    public bool HasPayload => Kind is LocalCapabilityKind.SetUiText or LocalCapabilityKind.ScrollUi or LocalCapabilityKind.SetUiRange;

    /// <summary>For a UI payload kind: the element id.</summary>
    public string ElementPart => HasPayload && Name.IndexOf('\n') is var i and >= 0 ? Name[..i] : Name;

    /// <summary>For a UI payload kind: the text to set, the scroll direction and amount, or the percentage.</summary>
    public string TextPart => HasPayload && Name.IndexOf('\n') is var i and >= 0 ? Name[(i + 1)..] : string.Empty;

    /// <summary>For closing all windows of an application: the application name and the approved count.</summary>
    public (string Application, int Count)? ApplicationAndCount
    {
        get
        {
            var separator = Name.LastIndexOf('|');
            return Kind == LocalCapabilityKind.CloseAllWindows && separator > 0 && int.TryParse(Name[(separator + 1)..], out var count)
                ? (Name[..separator], count)
                : null;
        }
    }

    public static LocalCapabilityInvocation? From(LocalCapabilityKind kind, string? name, IApplicationCatalog? catalog = null, string? displayName = null)
    {
        switch (kind)
        {
            case LocalCapabilityKind.OpenInstalledApplication:
                // The name here is a catalog application id. It must name a launchable (non-restricted) catalog entry.
                return catalog?.ById(name) is { Restricted: false } app
                    ? new LocalCapabilityInvocation(kind, app.Id) { DisplayName = app.DisplayName }
                    : null;
            case LocalCapabilityKind.TerminateProcess:
                var process = ProcessNames.Normalize(name);
                return process is null ? null : new LocalCapabilityInvocation(kind, process);
            case LocalCapabilityKind.FocusWindow:
            case LocalCapabilityKind.MinimizeWindow:
            case LocalCapabilityKind.MaximizeWindow:
            case LocalCapabilityKind.RestoreWindow:
            case LocalCapabilityKind.CloseWindow:
                return name is not null && WindowIdPattern().IsMatch(name) ? new LocalCapabilityInvocation(kind, name) { DisplayName = displayName } : null;
            case LocalCapabilityKind.CloseAllWindows:
                var separator = name?.LastIndexOf('|') ?? -1;
                return name is not null && separator is > 0 and <= 80 && int.TryParse(name[(separator + 1)..], out var count) && count is >= 2 and <= 50
                    ? new LocalCapabilityInvocation(kind, name) { DisplayName = displayName ?? name[..separator] }
                    : null;
            case LocalCapabilityKind.InvokeUiElement:
                return name is not null && ElementIdPattern().IsMatch(name) ? new LocalCapabilityInvocation(kind, name) { DisplayName = displayName } : null;
            case LocalCapabilityKind.SetUiText:
                var line = name?.IndexOf('\n') ?? -1;
                return name is not null && line > 0 && ElementIdPattern().IsMatch(name[..line])
                       && name[(line + 1)..] is { Length: > 0 and <= MaxTextLength } text && !text.Any(char.IsControl)
                    ? new LocalCapabilityInvocation(kind, name) { DisplayName = displayName }
                    : null;
            case LocalCapabilityKind.ScrollUi:
            case LocalCapabilityKind.SetUiRange:
                var split = name?.IndexOf('\n') ?? -1;
                return name is not null && split > 0 && ElementIdPattern().IsMatch(name[..split])
                       && (kind == LocalCapabilityKind.ScrollUi ? ScrollPayloadPattern() : PercentPayloadPattern()).IsMatch(name[(split + 1)..])
                    ? new LocalCapabilityInvocation(kind, name) { DisplayName = displayName }
                    : null;
            case LocalCapabilityKind.SystemControl:
                return SystemAction.TryParse(name) is { } action ? new LocalCapabilityInvocation(kind, action.Canonical) { DisplayName = displayName ?? action.Describe } : null;
            case LocalCapabilityKind.ComputerControl:
                return ComputerAction.TryParse(name) is { } computerAction
                    ? new LocalCapabilityInvocation(kind, computerAction.Canonical) { DisplayName = displayName ?? computerAction.Describe }
                    : null;
            case LocalCapabilityKind.ControlExpansion:
                return ControlAction.TryParse(name) is { } control
                    ? new LocalCapabilityInvocation(kind, control.Canonical) { DisplayName = displayName ?? control.Describe }
                    : null;
            default:
                return null;
        }
    }

    /// <summary>Maps a Brain tool call to its capability invocation, or null if the tool is not a protected capability or its target does not resolve.</summary>
    public static LocalCapabilityInvocation? FromTool(
        string toolName, ToolArguments arguments, IApplicationCatalog catalog, DesktopControl? desktop = null, ComputerControl? computer = null,
        ControlSuite? control = null)
    {
        if (control is not null && ControlTools.IsControlTool(toolName))
        {
            return ControlTools.ActionFor(toolName, arguments, control) is { } expanded
                ? From(LocalCapabilityKind.ControlExpansion, expanded.Canonical, catalog, expanded.Describe)
                : null;
        }

        if (ComputerControl.IsComputerTool(toolName))
        {
            // The model supplied names and intent only; the computer module resolves them to concrete, validated paths and item states.
            return (computer ?? ComputerControl.Default).Build(toolName, arguments, catalog, desktop).Action is { } built
                ? From(LocalCapabilityKind.ComputerControl, built.Canonical, catalog, built.Describe)
                : null;
        }

        switch (toolName)
        {
            case WindowsTools.OpenApplication:
                // The model supplies only a name; the trusted catalog turns it into an application id, or into nothing.
                return catalog.Resolve(arguments.GetString("name")) is AppResolution.Unique unique
                    ? From(LocalCapabilityKind.OpenInstalledApplication, unique.App.Id, catalog)
                    : null;
            case WindowsTools.TerminateProcess:
                return From(LocalCapabilityKind.TerminateProcess, arguments.GetString("name"));
            case WindowsTools.FocusWindow:
            case WindowsTools.MinimizeWindow:
            case WindowsTools.MaximizeWindow:
            case WindowsTools.RestoreWindow:
                var kind = toolName switch
                {
                    WindowsTools.FocusWindow => LocalCapabilityKind.FocusWindow,
                    WindowsTools.MinimizeWindow => LocalCapabilityKind.MinimizeWindow,
                    WindowsTools.MaximizeWindow => LocalCapabilityKind.MaximizeWindow,
                    _ => LocalCapabilityKind.RestoreWindow,
                };
                return desktop?.Resolve(arguments.GetString("target")) is WindowResolution.Unique window
                    ? From(kind, window.Window.Id, catalog, window.Window.Application)
                    : null;
            case WindowsTools.CloseApplication:
                return CloseFrom(arguments, catalog, desktop);
            case WindowsTools.InvokeUiElement:
                return desktop?.FindElement(arguments.GetString("element"), arguments.GetString("target"), arguments.GetString("name"), null, ElementPurpose.Operate) is ElementLookup.Found invoke
                    ? From(LocalCapabilityKind.InvokeUiElement, invoke.Element.Id, catalog, ElementLabel(invoke))
                    : null;
            case WindowsTools.SetUiText:
                return desktop?.FindElement(arguments.GetString("element"), arguments.GetString("target"), arguments.GetString("name"), null, ElementPurpose.Text) is ElementLookup.Found set
                    ? From(LocalCapabilityKind.SetUiText, set.Element.Id + "\n" + arguments.GetString("text"), catalog, ElementLabel(set))
                    : null;
            case WindowsTools.ScrollUi:
                var direction = arguments.GetString("direction");
                var into = direction == "into_view";
                var amount = arguments.GetString("amount") ?? "large";
                if (!into && (direction is not ("up" or "down" or "left" or "right") || amount is not ("small" or "large")))
                {
                    return null;
                }

                return desktop?.FindElement(arguments.GetString("element"), arguments.GetString("target"), arguments.GetString("name"), null,
                    into ? ElementPurpose.ScrollIntoView : ElementPurpose.Scroll, direction) is ElementLookup.Found view
                    ? From(LocalCapabilityKind.ScrollUi, view.Element.Id + "\n" + (into ? "into-view" : direction + ":" + amount), catalog, ElementLabel(view))
                    : null;
            case WindowsTools.SetUiRange:
                return arguments.GetInt("percent") is { } percent
                       && desktop?.FindElement(arguments.GetString("element"), arguments.GetString("target"), arguments.GetString("name"), null, ElementPurpose.Range) is ElementLookup.Found slider
                    ? From(LocalCapabilityKind.SetUiRange, slider.Element.Id + "\n" + percent.ToString(System.Globalization.CultureInfo.InvariantCulture), catalog, ElementLabel(slider))
                    : null;
            default:
                return SystemAction.FromTool(toolName, arguments) is { } system
                    ? From(LocalCapabilityKind.SystemControl, system.Canonical, catalog, system.Describe)
                    : null;
        }
    }

    public static string ElementLabel(ElementLookup.Found found) =>
        (found.Element.Name.Length > 0 ? found.Element.Name : found.Element.ControlType) + " in " + found.Window.Application;

    private static LocalCapabilityInvocation? CloseFrom(ToolArguments arguments, IApplicationCatalog catalog, DesktopControl? desktop)
    {
        if (desktop is null)
        {
            return null;
        }

        var resolution = desktop.Resolve(arguments.GetString("target"));
        if (arguments.GetString("scope") == "all")
        {
            // Every window, but only with a count the owner is shown: the count must match the windows that exist right now.
            var application = resolution switch
            {
                WindowResolution.AmbiguousWindows many => many.Windows[0].Application,
                WindowResolution.Unique one => one.Window.Application,
                _ => null,
            };
            if (application is null)
            {
                return null;
            }

            var count = desktop.WindowsOfApplication(application).Count;
            return arguments.GetInt("count") == count ? From(LocalCapabilityKind.CloseAllWindows, $"{application}|{count}", catalog) : null;
        }

        return resolution is WindowResolution.Unique target
            ? From(LocalCapabilityKind.CloseWindow, target.Window.Id, catalog, target.Window.Application)
            : null;
    }

    public bool Equals(LocalCapabilityInvocation? other) =>
        other is not null && Kind == other.Kind
        && string.Equals(Name, other.Name, HasPayload || Kind is LocalCapabilityKind.SystemControl or LocalCapabilityKind.ComputerControl or LocalCapabilityKind.ControlExpansion ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => Equals(obj as LocalCapabilityInvocation);

    public override int GetHashCode() => HashCode.Combine(Kind, HasPayload || Kind is LocalCapabilityKind.SystemControl or LocalCapabilityKind.ComputerControl or LocalCapabilityKind.ControlExpansion ? Name : Name.ToLowerInvariant());

    [GeneratedRegex("^win-[0-9a-f]{8}$")]
    private static partial Regex WindowIdPattern();

    [GeneratedRegex("^el-[0-9a-f]{8}-[0-9a-f]{8}$")]
    private static partial Regex ElementIdPattern();

    [GeneratedRegex("^(?:(?:up|down|left|right):(?:small|large)|into-view)$")]
    private static partial Regex ScrollPayloadPattern();

    [GeneratedRegex("^(?:100|[1-9]?[0-9])$")]
    private static partial Regex PercentPayloadPattern();
}
