using System.Diagnostics.CodeAnalysis;

namespace Jarvis.Core.Lifecycle;

/// <summary>
/// The eight canonical Task states. A closed set: the constructor is private, so no other
/// value can be constructed. SUCCEEDED, FAILED and CANCELLED are terminal.
/// There is no PLANNING, REJECTED, RECONCILING or PAUSING state.
/// </summary>
public sealed class TaskState
{
    private TaskState(string name, bool isTerminal)
    {
        Name = name;
        IsTerminal = isTerminal;
    }

    public string Name { get; }

    public bool IsTerminal { get; }

    public static readonly TaskState Created = new("CREATED", false);
    public static readonly TaskState Ready = new("READY", false);
    public static readonly TaskState Running = new("RUNNING", false);
    public static readonly TaskState Waiting = new("WAITING", false);
    public static readonly TaskState Paused = new("PAUSED", false);
    public static readonly TaskState Succeeded = new("SUCCEEDED", true);
    public static readonly TaskState Failed = new("FAILED", true);
    public static readonly TaskState Cancelled = new("CANCELLED", true);

    public static IReadOnlyList<TaskState> All { get; } =
        [Created, Ready, Running, Waiting, Paused, Succeeded, Failed, Cancelled];

    /// <summary>True only for one of the eight canonical instances.</summary>
    public static bool IsCanonical([NotNullWhen(true)] TaskState? state) =>
        state is not null && All.Any(candidate => ReferenceEquals(candidate, state));

    public static bool TryParse(string? name, [NotNullWhen(true)] out TaskState? state)
    {
        state = All.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
        return state is not null;
    }

    public override string ToString() => Name;
}