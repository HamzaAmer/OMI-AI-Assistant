using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>Whether an active attempt has reached the safe boundary at which a Task may be paused.</summary>
public abstract record SafePauseBoundaryResult
{
    private protected SafePauseBoundaryResult()
    {
    }

    /// <summary>The boundary is reached. <see cref="Evidence"/> is opaque evidence the application supplies to Core.</summary>
    public sealed record Reached(EvidenceReference Evidence) : SafePauseBoundaryResult;

    public sealed record NotReached : SafePauseBoundaryResult;

    /// <summary>The boundary could not be determined. This fails closed, like <see cref="NotReached"/>.</summary>
    public sealed record Unavailable : SafePauseBoundaryResult;
}

/// <summary>
/// Trusted source of safe-pause-boundary confirmation for a RUNNING Task, answered from the execution/orchestration side.
/// Callers of the application cannot supply this evidence. It is not a general runtime API and assumes no transport.
/// </summary>
public interface ITaskControlBoundaryPort
{
    Task<SafePauseBoundaryResult> ConfirmSafePauseBoundaryAsync(TaskId taskId, ExecutionAttemptId activeAttempt, CancellationToken cancellationToken = default);
}
