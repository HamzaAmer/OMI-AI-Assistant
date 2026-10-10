using Jarvis.Application.Ports;
using Jarvis.Brain;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Runtime;

public enum LocalCapabilityKind
{
    OpenApplication,
    TerminateProcess,
}

/// <summary>
/// The immutable protected capability invocation of an Operation: which capability, on which validated target. Only these two
/// shapes exist; the Application treats it as an opaque reference and only this local adapter layer reads it. Value-compared, so the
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

    /// <summary>The validated application name or process name. Never a path, a PID or a command.</summary>
    public string Name { get; }

    public string Describe => $"{Kind}:{Name}";

    public static LocalCapabilityInvocation? From(LocalCapabilityKind kind, string? name)
    {
        switch (kind)
        {
            case LocalCapabilityKind.OpenApplication:
                var app = ApplicationAllowlist.Resolve(name);
                return app is null ? null : new LocalCapabilityInvocation(kind, app.DisplayName);
            case LocalCapabilityKind.TerminateProcess:
                var process = ProcessNames.Normalize(name);
                return process is null ? null : new LocalCapabilityInvocation(kind, process);
            default:
                return null;
        }
    }

    /// <summary>Maps an approved Brain tool call to its capability invocation, or null if the tool is not a protected capability.</summary>
    public static LocalCapabilityInvocation? FromTool(string toolName, ToolArguments arguments) => toolName switch
    {
        WindowsTools.OpenApplication => From(LocalCapabilityKind.OpenApplication, arguments.GetString("name")),
        WindowsTools.TerminateProcess => From(LocalCapabilityKind.TerminateProcess, arguments.GetString("name")),
        _ => null,
    };

    public bool Equals(LocalCapabilityInvocation? other) =>
        other is not null && Kind == other.Kind && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => Equals(obj as LocalCapabilityInvocation);

    public override int GetHashCode() => HashCode.Combine(Kind, Name.ToLowerInvariant());
}
