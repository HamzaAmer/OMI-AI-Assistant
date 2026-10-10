using System.Collections.Immutable;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.TaskWorkflows;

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
