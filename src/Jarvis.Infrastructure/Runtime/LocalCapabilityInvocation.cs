using Jarvis.Application.Ports;
using Jarvis.Brain;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Runtime;

public enum LocalCapabilityKind
{
    /// <summary>Open an ordinary installed application from the trusted catalog. A low-risk class: policy grants it without an owner tap.</summary>
    OpenInstalledApplication,

    /// <summary>Close a running application. Always needs the owner's approval.</summary>
    TerminateProcess,
}

public static class LocalCapabilityKindExtensions
{
    /// <summary>Whether standing local policy (not a per-call owner approval) is what authorizes this class.</summary>
    public static bool IsLowRisk(this LocalCapabilityKind kind) => kind == LocalCapabilityKind.OpenInstalledApplication;
}

/// <summary>
/// The immutable protected capability invocation of an Operation: which capability, on which validated target (a trusted catalog
/// application id, or a plain process name). Only these two shapes exist; the Application treats it as an opaque reference and only this local adapter layer reads it. Value-compared, so the
/// same intent is always the same invocation.
/// </summary>
public sealed class LocalCapabilityInvocation : CapabilityInvocationReference, IEquatable<LocalCapabilityInvocation>
{
    private LocalCapabilityInvocation(LocalCapabilityKind kind, string name)
    {
        Kind = kind;
        Name = name;
    }

    public LocalCapabilityKind Kind { get; }

    /// <summary>The catalog application id or the validated process name. Never a path, a PID or a command.</summary>
    public string Name { get; }

    /// <summary>The application's display name, for messages only. Not part of the invocation's identity.</summary>
    public string? DisplayName { get; private init; }

    public string Describe => $"{Kind}:{Name}";

    public string Readable => DisplayName ?? Name;

    public static LocalCapabilityInvocation? From(LocalCapabilityKind kind, string? name, IApplicationCatalog? catalog = null)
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
            default:
                return null;
        }
    }

    /// <summary>Maps an approved Brain tool call to its capability invocation, or null if the tool is not a protected capability.</summary>
    public static LocalCapabilityInvocation? FromTool(string toolName, ToolArguments arguments, IApplicationCatalog catalog) => toolName switch
    {
        // The model supplies only a name; the trusted catalog turns it into an application id, or into nothing.
        WindowsTools.OpenApplication => catalog.Resolve(arguments.GetString("name")) is AppResolution.Unique unique
            ? From(LocalCapabilityKind.OpenInstalledApplication, unique.App.Id, catalog)
            : null,
        WindowsTools.TerminateProcess => From(LocalCapabilityKind.TerminateProcess, arguments.GetString("name")),
        _ => null,
    };

    public bool Equals(LocalCapabilityInvocation? other) =>
        other is not null && Kind == other.Kind && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => Equals(obj as LocalCapabilityInvocation);

    public override int GetHashCode() => HashCode.Combine(Kind, Name.ToLowerInvariant());
}
