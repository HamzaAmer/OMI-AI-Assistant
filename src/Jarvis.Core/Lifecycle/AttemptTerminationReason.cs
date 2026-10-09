using System.Diagnostics.CodeAnalysis;

namespace Jarvis.Core.Lifecycle;

/// <summary>
/// Why a Task Execution Attempt stopped (Attempt Termination). Distinct from an Execution Result
/// and not a Task state.
/// </summary>
public sealed class AttemptTerminationReason
{
    private AttemptTerminationReason(string name) => Name = name;

    public string Name { get; }

    public static readonly AttemptTerminationReason Completed = new("COMPLETED");
    public static readonly AttemptTerminationReason Waiting = new("WAITING");
    public static readonly AttemptTerminationReason Paused = new("PAUSED");
    public static readonly AttemptTerminationReason Cancelled = new("CANCELLED");
    public static readonly AttemptTerminationReason Handoff = new("HANDOFF");
    public static readonly AttemptTerminationReason RuntimeInterruption = new("RUNTIME_INTERRUPTION");
    public static readonly AttemptTerminationReason AttemptFailure = new("ATTEMPT_FAILURE");

    public static IReadOnlyList<AttemptTerminationReason> All { get; } =
        [Completed, Waiting, Paused, Cancelled, Handoff, RuntimeInterruption, AttemptFailure];

    public static bool IsCanonical([NotNullWhen(true)] AttemptTerminationReason? reason) =>
        reason is not null && All.Any(candidate => ReferenceEquals(candidate, reason));

    public override string ToString() => Name;
}