using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.Ports;

/// <summary>Whether a CREATED Task is eligible to become READY.</summary>
public abstract record ReadinessDecision
{
    private protected ReadinessDecision()
    {
    }

    /// <summary>The Task is eligible. <see cref="Cause"/> is the trusted reason the application supplies to Core for CREATED to READY.</summary>
    public sealed record Ready(EvidenceReference Cause) : ReadinessDecision;

    /// <summary>The Task is not eligible yet.</summary>
    public sealed record NotReady : ReadinessDecision;

    /// <summary>Eligibility could not be determined. Nothing is changed.</summary>
    public sealed record Unavailable : ReadinessDecision;
}

/// <summary>
/// Determines whether a CREATED Task may become READY and supplies the cause Core requires for that transition. Callers of the
/// application cannot supply the cause. It assumes no orchestrator, scheduler or transport, and applies no policy or audit.
/// </summary>
public interface ITaskReadinessDecisionPort
{
    Task<ReadinessDecision> DecideReadinessAsync(TaskSnapshot task, CancellationToken cancellationToken = default);
}
