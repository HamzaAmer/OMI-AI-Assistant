using System.Collections.Immutable;
using Jarvis.Core.Facts;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Operations;

/// <summary>Why an Operation decision was refused. Specific to Operation execution semantics.</summary>
public enum OperationViolationCategory
{
    /// <summary>Required context is missing or malformed.</summary>
    MissingOrMalformedContext,

    /// <summary>The Task is not in a state that allows the request (not RUNNING, mismatched, or inconsistent).</summary>
    TaskPreconditionNotMet,

    /// <summary>The supplied Task Execution Attempt is not the Task's active one.</summary>
    ExecutionAttemptMismatch,

    /// <summary>Attempts must be sequential and uniquely identified: one active attempt, no reused identity, the right attempt completed.</summary>
    AttemptSequencing,

    /// <summary>The Operation already succeeded or failed terminally and takes no further attempt.</summary>
    OperationClosed,

    /// <summary>A retry is not eligible without the evidence its last failure class requires.</summary>
    RetryNotEligible,

    /// <summary>An unknown outcome has not been resolved by reconciliation, so no attempt may start.</summary>
    UnresolvedUnknownOutcome,

    /// <summary>The reconciliation record cannot be applied.</summary>
    ReconciliationRestriction,

    /// <summary>The supplied Operation already violates a Core invariant.</summary>
    InconsistentInputOperation,

    /// <summary>The Operation and the Task it belongs to contradict each other.</summary>
    InconsistentTaskOperation,

    /// <summary>A Task Execution Result cannot be associated with the Task Execution Attempt it names.</summary>
    ResultAssociation,
}

/// <summary>A structured reason for refusing an Operation decision: a category and a stable rule identifier.</summary>
public sealed record OperationViolation(OperationViolationCategory Category, string Rule);

/// <summary>What an accepted Operation decision changed.</summary>
public enum OperationChange
{
    OperationRegistered,
    AttemptStarted,
    AttemptCompleted,
    ReconciliationRecorded,
}

/// <summary>
/// The Task lifecycle requirement created by recording an unknown outcome: the application layer MUST request
/// RUNNING to WAITING with Wait Reason Outcome Reconciliation. This is a mandatory consistency obligation of the
/// application layer, not advisory metadata, and it is produced for every accepted Unknown Outcome completion and for
/// nothing else. It is data only: Core never applies it and the Operation decision never mutates the Task.
/// </summary>
public sealed record RequiredTaskTransition(TaskState From, TaskState To, WaitReason WaitReason);

/// <summary>The outcome of an Operation request. Only Core can construct one; Core performs no external effect.</summary>
public abstract record OperationDecision
{
    private protected OperationDecision()
    {
    }

    public abstract bool IsAccepted { get; }
}

/// <summary>The request is valid; <see cref="Result"/> is the new Operation. The Task is not touched.</summary>
public sealed record OperationAccepted : OperationDecision
{
    internal OperationAccepted(
        Operation result,
        OperationChange change,
        Timestamp occurredAt,
        RequiredTaskTransition? requiredTaskTransition,
        IEnumerable<CoreFact> facts)
    {
        Result = result;
        Change = change;
        OccurredAt = occurredAt;
        RequiredTaskTransition = requiredTaskTransition;
        Facts = [.. facts];
    }

    public Operation Result { get; }

    public OperationChange Change { get; }

    /// <summary>The explicit time supplied for this change.</summary>
    public Timestamp OccurredAt { get; }

    /// <summary>Present exactly when an unknown outcome was recorded: the Task transition the application layer must request.</summary>
    public RequiredTaskTransition? RequiredTaskTransition { get; }

    /// <summary>True when Outcome Reconciliation is required before this Operation can continue.</summary>
    public bool RequiresOutcomeReconciliation => RequiredTaskTransition is not null;

    /// <summary>The Core facts this change produced, in a fixed order. Core never publishes them.</summary>
    public ImmutableArray<CoreFact> Facts { get; }

    public override bool IsAccepted => true;

    public bool Equals(OperationAccepted? other) =>
        other is not null
        && Result.Equals(other.Result)
        && Change == other.Change
        && OccurredAt.Equals(other.OccurredAt)
        && Equals(RequiredTaskTransition, other.RequiredTaskTransition)
        && Facts.SequenceEqual(other.Facts);

    public override int GetHashCode() => HashCode.Combine(Result, Change, OccurredAt, RequiredTaskTransition, Facts.Length);
}

/// <summary>The request was refused; the Operation and the Task are unchanged.</summary>
public sealed record OperationRejected : OperationDecision
{
    internal OperationRejected(IEnumerable<OperationViolation> violations)
    {
        ArgumentNullException.ThrowIfNull(violations);
        Violations = [.. violations];
    }

    public ImmutableArray<OperationViolation> Violations { get; }

    public OperationViolationCategory PrimaryCategory => Violations[0].Category;

    public override bool IsAccepted => false;

    public bool Equals(OperationRejected? other) => other is not null && Violations.SequenceEqual(other.Violations);

    public override int GetHashCode() => HashCode.Combine(Violations.Length, Violations.IsDefaultOrEmpty ? 0 : Violations[0].GetHashCode());
}