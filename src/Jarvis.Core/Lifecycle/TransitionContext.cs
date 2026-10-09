using Jarvis.Core.Reconciliation;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Lifecycle;

/// <summary>
/// Everything non-deterministic or external that a transition needs, supplied explicitly by the
/// application layer: timestamp, generated identities, evidence references. Core obtains none of it.
/// Every member is optional here; which members a transition requires is decided by Core.
/// </summary>
public sealed record TransitionContext
{
    public static TransitionContext Empty { get; } = new();

    public Timestamp? Timestamp { get; init; }

    /// <summary>Why the change is happening (required for Task-level conclusions).</summary>
    public EvidenceReference? Cause { get; init; }

    /// <summary>
    /// Control authorization context for a PAUSE, RESUME or CANCEL command, as supplied by the
    /// application layer. Core checks presence; it neither calls nor authenticates against a Policy Engine.
    /// </summary>
    public EvidenceReference? ControlAuthorization { get; init; }

    /// <summary>The Primary Task Executor to assign when entering RUNNING.</summary>
    public ExecutorReference? Executor { get; init; }

    /// <summary>The new Execution Attempt Identity (generated outside Core) when entering RUNNING.</summary>
    public ExecutionAttemptId? NewExecutionAttemptId { get; init; }

    /// <summary>Why the active attempt ended, when the Task leaves RUNNING.</summary>
    public AttemptTerminationReason? AttemptTermination { get; init; }

    /// <summary>The Wait Reason when entering WAITING.</summary>
    public WaitReason? WaitReason { get; init; }

    /// <summary>Evidence that the active attempt reached its safe control boundary (RUNNING to PAUSED).</summary>
    public EvidenceReference? SafeBoundaryEvidence { get; init; }

    /// <summary>Evidence that the awaited condition cleared (WAITING to READY for ordinary reasons).</summary>
    public EvidenceReference? ConditionClearedEvidence { get; init; }

    /// <summary>Authoritative evidence that the goal is complete (to SUCCEEDED).</summary>
    public EvidenceReference? GoalCompleteEvidence { get; init; }

    /// <summary>The recorded handoff when an attempt ends because of executor handoff.</summary>
    public EvidenceReference? HandoffRecord { get; init; }

    /// <summary>The Reconciliation Disposition when leaving an Outcome Reconciliation wait.</summary>
    public ReconciliationDispositionEvidence? ReconciliationDisposition { get; init; }
}