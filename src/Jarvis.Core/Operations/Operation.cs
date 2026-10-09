using System.Collections.Immutable;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Operations;

/// <summary>
/// An immutable snapshot of one logical Operation (one Action intent) of a Task, and its Operation Attempts
/// (one concrete try each). The Operation keeps one <see cref="OperationId"/> for all of its attempts, across
/// retries and across Task Execution Attempts; every attempt has its own <see cref="OperationAttemptId"/> and
/// records the Task Execution Attempt it ran under. There is no Operation state field: whether an Operation is
/// succeeded, terminally failed, blocked by an unknown outcome or open for another attempt is derived from the
/// recorded attempts and reconciliations. Core never infers whether two intents are equivalent: a new logical
/// intent is a new Operation.
/// The constructor does not validate; <see cref="Validate"/> reports any broken invariant.
/// </summary>
public sealed record Operation
{
    public Operation(
        TaskId taskId,
        OperationId id,
        IEnumerable<CompletedOperationAttempt>? completedAttempts,
        ActiveOperationAttempt? activeAttempt,
        IEnumerable<OperationReconciliation>? reconciliations)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        ArgumentNullException.ThrowIfNull(id);
        TaskId = taskId;
        Id = id;
        CompletedAttempts = completedAttempts is null ? ImmutableArray<CompletedOperationAttempt>.Empty : [.. completedAttempts];
        ActiveAttempt = activeAttempt;
        Reconciliations = reconciliations is null ? ImmutableArray<OperationReconciliation>.Empty : [.. reconciliations];
    }

    /// <summary>A new Operation with no attempts.</summary>
    public static Operation Create(TaskId taskId, OperationId id) => new(taskId, id, null, null, null);

    /// <summary>The Task this Operation belongs to.</summary>
    public TaskId TaskId { get; }

    public OperationId Id { get; }

    /// <summary>Finished attempts, oldest first. They are sequential: each started after the previous finished.</summary>
    public ImmutableArray<CompletedOperationAttempt> CompletedAttempts { get; }

    /// <summary>At most one attempt in flight.</summary>
    public ActiveOperationAttempt? ActiveAttempt { get; }

    /// <summary>Reconciliation dispositions recorded for attempts whose outcome was unknown (at most one per attempt).</summary>
    public ImmutableArray<OperationReconciliation> Reconciliations { get; }

    public CompletedOperationAttempt? LastCompletedAttempt => CompletedAttempts.IsDefaultOrEmpty ? null : CompletedAttempts[^1];

    /// <summary>The Execution Result of the most recent finished attempt; null when none has finished.</summary>
    public ExecutionResult? LastResult => LastCompletedAttempt?.Result;

    public bool HasActiveAttempt => ActiveAttempt is not null;

    public OperationReconciliation? ReconciliationOf(OperationAttemptId attemptId) =>
        Reconciliations.IsDefaultOrEmpty ? null : Reconciliations.FirstOrDefault(record => Equals(record.AttemptId, attemptId));

    /// <summary>True when any attempt, finished or in flight, has used this identity.</summary>
    public bool UsesAttemptId(OperationAttemptId attemptId) =>
        Equals(ActiveAttempt?.Id, attemptId) || CompletedAttempts.Any(attempt => Equals(attempt.Id, attemptId));

    private ReconciliationDisposition? LastDisposition =>
        LastCompletedAttempt is { } last ? ReconciliationOf(last.Id)?.Evidence.Disposition : null;

    /// <summary>The Operation achieved its effect: the last result was a success, or reconciliation confirmed a previous success.</summary>
    public bool IsSucceeded =>
        LastResult is { IsSuccess: true }
        || (LastResult is { IsUnknownOutcome: true } && ReferenceEquals(LastDisposition, ReconciliationDisposition.ConfirmedPreviousSuccess));

    /// <summary>The Operation will not be retried: a Permanent Failure, or reconciliation found a terminal unrecoverable result.</summary>
    public bool IsTerminallyFailed =>
        LastResult is { Classification: not null } result && ReferenceEquals(result.Classification, FailureClass.PermanentFailure)
        || (LastResult is { IsUnknownOutcome: true } && ReferenceEquals(LastDisposition, ReconciliationDisposition.TerminalUnrecoverableResult));

    /// <summary>The last attempt had an unknown outcome and no resolving disposition has been recorded: no attempt may start.</summary>
    public bool HasUnresolvedUnknownOutcome =>
        LastResult is { IsUnknownOutcome: true }
        && (LastDisposition is null || !LastDisposition.IsResolving);

    /// <summary>Reconciliation found it safe to execute again after an unknown outcome.</summary>
    public bool IsSafeToRetryAfterReconciliation =>
        LastResult is { IsUnknownOutcome: true } && ReferenceEquals(LastDisposition, ReconciliationDisposition.SafeFurtherExecution);

    /// <summary>Returns every invariant this Operation violates (empty when consistent).</summary>
    public IReadOnlyList<OperationViolation> Validate()
    {
        var violations = new List<OperationViolation>();

        void Inconsistent(string rule) => violations.Add(new OperationViolation(OperationViolationCategory.InconsistentInputOperation, rule));

        var completed = CompletedAttempts.IsDefaultOrEmpty ? ImmutableArray<CompletedOperationAttempt>.Empty : CompletedAttempts;
        var reconciliations = Reconciliations.IsDefaultOrEmpty ? ImmutableArray<OperationReconciliation>.Empty : Reconciliations;

        var ids = completed.Select(attempt => attempt.Id).ToList();
        if (ActiveAttempt is not null)
        {
            ids.Add(ActiveAttempt.Id);
        }

        if (ids.Distinct().Count() != ids.Count)
        {
            Inconsistent("operation.attempts.duplicateId");
        }

        if (completed.Any(attempt => attempt.Result is null))
        {
            Inconsistent("operation.attempt.result.missing");
            return violations;
        }

        // Attempts are sequential and a closed Operation takes no further attempt.
        for (var index = 0; index < completed.Length; index++)
        {
            var isFollowedByAttempt = index < completed.Length - 1 || ActiveAttempt is not null;
            if (isFollowedByAttempt && !CanBeFollowed(completed[index]))
            {
                Inconsistent("operation.attempt.afterClosed");
            }
        }

        var seen = new HashSet<OperationAttemptId>();
        foreach (var record in reconciliations)
        {
            var target = completed.FirstOrDefault(attempt => Equals(attempt.Id, record.AttemptId));
            if (target is null || !target.Result.IsUnknownOutcome)
            {
                Inconsistent("operation.reconciliation.orphan");
            }

            if (!seen.Add(record.AttemptId))
            {
                Inconsistent("operation.reconciliation.duplicate");
            }

            if (record.Evidence is null || !ReconciliationDisposition.IsCanonical(record.Evidence.Disposition))
            {
                Inconsistent("operation.reconciliation.disposition.undefined");
            }
        }

        return violations;
    }

    private bool CanBeFollowed(CompletedOperationAttempt attempt)
    {
        var result = attempt.Result;
        if (result.IsSuccess)
        {
            return false;
        }

        if (ReferenceEquals(result.Classification, FailureClass.PermanentFailure))
        {
            return false;
        }

        if (result.IsUnknownOutcome)
        {
            return ReferenceEquals(ReconciliationOf(attempt.Id)?.Evidence.Disposition, ReconciliationDisposition.SafeFurtherExecution);
        }

        return true;
    }

    public bool Equals(Operation? other) =>
        other is not null
        && TaskId.Equals(other.TaskId)
        && Id.Equals(other.Id)
        && Equals(ActiveAttempt, other.ActiveAttempt)
        && CompletedAttempts.SequenceEqual(other.CompletedAttempts)
        && Reconciliations.SequenceEqual(other.Reconciliations);

    public override int GetHashCode() => HashCode.Combine(TaskId, Id, ActiveAttempt, CompletedAttempts.Length, Reconciliations.Length);
}