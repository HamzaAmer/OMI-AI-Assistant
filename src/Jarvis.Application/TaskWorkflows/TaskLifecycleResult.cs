using System.Collections.Immutable;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.TaskWorkflows;

/// <summary>Why a Task is not closed from its Operation yet.</summary>
public enum ClosureBlocker
{
    /// <summary>The Operation still has an active attempt.</summary>
    AttemptStillActive,

    /// <summary>The Operation has no completed attempt.</summary>
    NoCompletedAttempt,

    /// <summary>An Unknown Outcome is unresolved. The Task belongs in WAITING for Outcome Reconciliation, not in a terminal state.</summary>
    UnresolvedUnknownOutcome,

    /// <summary>A transient or policy failure may still be retried, so Core does not make the Task terminal.</summary>
    RetryStillPossible,
}

/// <summary>The explicit outcome of a Task lifecycle workflow. Expected outcomes are results, never exceptions.</summary>
public abstract record TaskLifecycleResult
{
    private protected TaskLifecycleResult()
    {
    }

    /// <summary>
    /// The separate outcome of publishing the committed change's Core facts, or null when nothing was committed. A failure here
    /// (including a payload that could not be materialized) never undoes the committed Task.
    /// </summary>
    public EventPublicationResult? Publication { get; init; }

    /// <summary>A new Task was stored.</summary>
    public sealed record Created(TaskSnapshot Task, StateRevisionToken Revision, ImmutableArray<CoreFact> Facts) : TaskLifecycleResult;

    /// <summary>The Task moved from CREATED to READY.</summary>
    public sealed record MarkedReady(TaskSnapshot Task, StateRevisionToken Revision, ImmutableArray<CoreFact> Facts) : TaskLifecycleResult;

    /// <summary>The Task moved from READY to RUNNING with a new Execution Attempt.</summary>
    public sealed record Started(TaskSnapshot Task, StateRevisionToken Revision, ImmutableArray<CoreFact> Facts) : TaskLifecycleResult;

    /// <summary>
    /// The Task reached a terminal state (SUCCEEDED or FAILED) from its Operation's known outcome. Its attempt ended and the executor
    /// was released by Core in the same decision.
    /// </summary>
    public sealed record Closed(TaskSnapshot Task, StateRevisionToken Revision, ImmutableArray<CoreFact> Facts) : TaskLifecycleResult;

    public sealed record OperationNotFound(OperationId OperationId) : TaskLifecycleResult;

    /// <summary>The Task and Operation do not belong together, so nothing was changed.</summary>
    public sealed record InconsistentTaskOperation : TaskLifecycleResult;

    /// <summary>The Operation's current state does not justify closing the Task (see the reason). The Task was left as it is.</summary>
    public sealed record NotClosable(ClosureBlocker Reason) : TaskLifecycleResult;

    /// <summary>The authoritative result of the Operation's attempt could not be confirmed, so the Task was not closed.</summary>
    public sealed record ClosureEvidenceUnavailable : TaskLifecycleResult;

    public sealed record TaskNotFound(TaskId TaskId) : TaskLifecycleResult;

    /// <summary>The workflow does not apply to the Task's current state.</summary>
    public sealed record NotApplicable(TaskState State) : TaskLifecycleResult;

    public sealed record CoreRejected(ImmutableArray<Violation> Violations) : TaskLifecycleResult;

    /// <summary>The Task changed (or, for creation, already exists); nothing was stored and nothing was retried.</summary>
    public sealed record RepositoryConflict : TaskLifecycleResult;

    /// <summary>The Task is not yet eligible to become READY; nothing was changed.</summary>
    public sealed record NotReady : TaskLifecycleResult;

    /// <summary>Readiness could not be determined; nothing was changed.</summary>
    public sealed record ReadinessUnavailable : TaskLifecycleResult;

    /// <summary>An Operation of the Task has an unresolved Unknown Outcome, so the Task may not enter RUNNING; nothing was changed.</summary>
    public sealed record OutcomeReconciliationPending : TaskLifecycleResult;

    /// <summary>It could not be determined whether the Task may enter RUNNING; nothing was changed.</summary>
    public sealed record ConsistencyQueryUnavailable : TaskLifecycleResult;

    /// <summary>No executor assignment could be obtained; nothing was changed.</summary>
    public sealed record ExecutorUnavailable : TaskLifecycleResult;

    /// <summary>The assignment authority declined; nothing was changed.</summary>
    public sealed record ExecutorRejected : TaskLifecycleResult;
}
