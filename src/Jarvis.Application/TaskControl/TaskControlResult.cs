using System.Collections.Immutable;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.TaskControl;

/// <summary>The state of the Audit Intent behind a Task control result.</summary>
public enum TaskControlAuditStatus
{
    /// <summary>Completion evidence was durably recorded.</summary>
    Closed,

    /// <summary>Completion evidence could not be recorded; an Audit Gap Incident was.</summary>
    GapRecorded,

    /// <summary>Completion evidence and the Audit Gap Incident both could not be recorded. Critical.</summary>
    GapUnrecorded,
}

/// <summary>The explicit outcome of a Task control request. Expected outcomes are results, never exceptions.</summary>
public abstract record TaskControlResult
{
    private protected TaskControlResult()
    {
    }

    /// <summary>
    /// Whether the Audit Intent recorded for this request was closed. It is <see cref="TaskControlAuditStatus.Closed"/> unless
    /// completion evidence could not be recorded; the primary result is never altered by it. Not applicable to
    /// <see cref="AuditUnavailableBeforeMutation"/>, <see cref="TaskNotFound"/> and the unrecorded-intent cases, where no intent exists.
    /// </summary>
    public TaskControlAuditStatus Audit { get; init; } = TaskControlAuditStatus.Closed;

    /// <summary>
    /// The separate outcome of publishing the committed change's Core facts, or null when nothing was committed and so nothing was
    /// published. A failure here never undoes the committed Task and is independent of <see cref="Audit"/>.
    /// </summary>
    public EventPublicationResult? Publication { get; init; }

    /// <summary>The change was committed and its completion evidence recorded.</summary>
    public sealed record Applied(TaskSnapshot Task, StateRevisionToken Revision, ImmutableArray<CoreFact> Facts) : TaskControlResult;

    public sealed record TaskNotFound(TaskId TaskId) : TaskControlResult;

    /// <summary>The command does not apply to the Task's current state (for example RESUME of a Task that is not PAUSED).</summary>
    public sealed record CommandNotApplicable(TaskState State) : TaskControlResult;

    public sealed record PolicyDenied : TaskControlResult;

    public sealed record PolicyUnavailable : TaskControlResult;

    /// <summary>A RUNNING Task's active attempt has not reached its safe pause boundary; nothing was changed.</summary>
    public sealed record SafeBoundaryNotReached : TaskControlResult;

    /// <summary>The safe pause boundary could not be determined; nothing was changed.</summary>
    public sealed record SafeBoundaryUnavailable : TaskControlResult;

    /// <summary>No durable Audit Intent could be recorded, so nothing was decided or changed.</summary>
    public sealed record AuditUnavailableBeforeMutation : TaskControlResult;

    public sealed record CoreRejected(ImmutableArray<Violation> Violations) : TaskControlResult;

    /// <summary>The Task changed since it was read; nothing was stored and nothing was retried.</summary>
    public sealed record RepositoryConflict : TaskControlResult;

    /// <summary>The change is committed and stays committed, but its completion evidence is missing; an Audit Gap Incident was recorded.</summary>
    public sealed record AppliedWithAuditGap(Applied Change) : TaskControlResult;

    /// <summary>
    /// CRITICAL: the change is committed, its completion evidence is missing, and the Audit Gap Incident could not be recorded either.
    /// </summary>
    public sealed record AppliedWithUnrecordedAuditGap(Applied Change) : TaskControlResult;
}