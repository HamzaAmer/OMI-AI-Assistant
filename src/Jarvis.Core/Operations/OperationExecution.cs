using Jarvis.Core.Facts;
using Jarvis.Core.Failure;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Operations;

/// <summary>
/// The Operation / Operation Attempt decision engine. Each method takes an immutable Operation (and, to start an
/// attempt, the Task as an immutable snapshot) plus explicit context, and returns a deterministic decision with a
/// new Operation. It never changes the Task, persists, publishes, calls a Policy Engine or Capability Runtime,
/// performs the external Action, creates identities or runs reconciliation. When an unknown outcome is recorded it
/// only states, as data, the Task transition the application layer is obliged to request.
/// </summary>
public static class OperationExecution
{
    /// <summary>
    /// Registers a new Operation (one logical Action intent) for a Task. Registering needs the Task to be RUNNING with an
    /// active Task Execution Attempt. The Operation identity is supplied; Core creates none.
    /// </summary>
    public static OperationDecision Register(TaskSnapshot task, RegisterOperationContext? context)
    {
        ArgumentNullException.ThrowIfNull(task);
        var ctx = context ?? RegisterOperationContext.Empty;

        if (task.Validate().Count > 0)
        {
            return Reject(OperationViolationCategory.TaskPreconditionNotMet, "task.inconsistent");
        }

        var violations = new List<OperationViolation>();

        if (ctx.OperationId is null)
        {
            violations.Add(new OperationViolation(OperationViolationCategory.MissingOrMalformedContext, "context.operationId.missing"));
        }

        if (ctx.RegisteredAt is null)
        {
            violations.Add(new OperationViolation(OperationViolationCategory.MissingOrMalformedContext, "context.registeredAt.missing"));
        }

        if (!ReferenceEquals(task.State, TaskState.Running))
        {
            violations.Add(new OperationViolation(OperationViolationCategory.TaskPreconditionNotMet, "task.notRunning"));
        }
        else if (task.ActiveAttempt is null)
        {
            violations.Add(new OperationViolation(OperationViolationCategory.TaskPreconditionNotMet, "task.noActiveAttempt"));
        }

        if (violations.Count > 0)
        {
            return new OperationRejected(violations);
        }

        var operation = Operation.Create(task.Id, ctx.OperationId!);
        CoreFact[] facts = [new OperationRegistered(task.Id, ctx.RegisteredAt!.Value, ctx.OperationId!)];
        return new OperationAccepted(operation, OperationChange.OperationRegistered, ctx.RegisteredAt.Value, null, facts);
    }

    /// <summary>Starts a new concrete try of the Operation under the Task's active Task Execution Attempt.</summary>
    public static OperationDecision StartAttempt(Operation operation, TaskSnapshot task, StartAttemptContext? context)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(task);
        var ctx = context ?? StartAttemptContext.Empty;

        var sanity = operation.Validate();
        if (sanity.Count > 0)
        {
            return new OperationRejected(sanity);
        }

        if (task.Validate().Count > 0)
        {
            return Reject(OperationViolationCategory.TaskPreconditionNotMet, "task.inconsistent");
        }

        var violations = new List<OperationViolation>();

        void Add(OperationViolationCategory category, string rule) => violations.Add(new OperationViolation(category, rule));

        // Context.
        if (ctx.NewAttemptId is null)
        {
            Add(OperationViolationCategory.MissingOrMalformedContext, "context.attemptId.missing");
        }

        if (ctx.ExecutionAttemptId is null)
        {
            Add(OperationViolationCategory.MissingOrMalformedContext, "context.executionAttemptId.missing");
        }

        if (ctx.StartedAt is null)
        {
            Add(OperationViolationCategory.MissingOrMalformedContext, "context.startedAt.missing");
        }

        // The Task: RUNNING, with an active Task Execution Attempt, and the one the caller says it is running under.
        if (!task.Id.Equals(operation.TaskId))
        {
            Add(OperationViolationCategory.TaskPreconditionNotMet, "task.mismatch");
        }

        if (!ReferenceEquals(task.State, TaskState.Running))
        {
            Add(OperationViolationCategory.TaskPreconditionNotMet, "task.notRunning");
        }
        else if (task.ActiveAttempt is null)
        {
            Add(OperationViolationCategory.TaskPreconditionNotMet, "task.noActiveAttempt");
        }
        else if (ctx.ExecutionAttemptId is not null && !ctx.ExecutionAttemptId.Equals(task.ActiveAttempt))
        {
            Add(OperationViolationCategory.ExecutionAttemptMismatch, "executionAttempt.mismatch");
        }

        // The Operation: still open, one active attempt at most, fresh attempt identity, no unresolved unknown outcome.
        var closed = false;
        if (operation.IsSucceeded)
        {
            closed = true;
            Add(OperationViolationCategory.OperationClosed, "operation.succeeded");
        }
        else if (operation.IsTerminallyFailed)
        {
            closed = true;
            Add(OperationViolationCategory.OperationClosed, "operation.terminallyFailed");
        }

        if (operation.HasActiveAttempt)
        {
            Add(OperationViolationCategory.AttemptSequencing, "attempt.alreadyActive");
        }

        if (ctx.NewAttemptId is not null && operation.UsesAttemptId(ctx.NewAttemptId))
        {
            Add(OperationViolationCategory.AttemptSequencing, "attempt.id.duplicate");
        }

        var blockedByUnknownOutcome = operation.HasUnresolvedUnknownOutcome;
        if (blockedByUnknownOutcome)
        {
            Add(OperationViolationCategory.UnresolvedUnknownOutcome, "operation.unknownOutcome.unresolved");
        }

        // Retry eligibility, by what the last attempt's classification requires.
        if (!closed && !blockedByUnknownOutcome && !operation.HasActiveAttempt && operation.LastResult is { Classification: not null } last)
        {
            if (ReferenceEquals(last.Classification, FailureClass.TransientFailure) && ctx.SafeRetryEvidence is null)
            {
                Add(OperationViolationCategory.RetryNotEligible, "retry.transient.safeContext.missing");
            }
            else if (ReferenceEquals(last.Classification, FailureClass.PolicyFailure) && ctx.PolicyRetryEligibilityEvidence is null)
            {
                Add(OperationViolationCategory.RetryNotEligible, "retry.policy.eligibility.missing");
            }

            // An unknown outcome that reconciliation found safe to execute again is eligible without further evidence.
        }

        if (violations.Count > 0)
        {
            return new OperationRejected(violations);
        }

        var started = new ActiveOperationAttempt(ctx.NewAttemptId!, ctx.ExecutionAttemptId!, ctx.StartedAt!.Value);
        var result = new Operation(operation.TaskId, operation.Id, operation.CompletedAttempts, started, operation.Reconciliations);
        CoreFact[] facts =
        [
            new OperationAttemptStarted(operation.TaskId, ctx.StartedAt.Value, operation.Id, ctx.NewAttemptId!, ctx.ExecutionAttemptId!),
        ];
        return new OperationAccepted(result, OperationChange.AttemptStarted, ctx.StartedAt.Value, null, facts);
    }

    /// <summary>
    /// Completes the active attempt with its Execution Result. The Task is not changed. An Unknown Outcome blocks the
    /// Operation and is reported as requiring Outcome Reconciliation.
    /// </summary>
    public static OperationDecision CompleteAttempt(Operation operation, CompleteAttemptContext? context)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var ctx = context ?? CompleteAttemptContext.Empty;

        var sanity = operation.Validate();
        if (sanity.Count > 0)
        {
            return new OperationRejected(sanity);
        }

        var violations = new List<OperationViolation>();

        void Add(OperationViolationCategory category, string rule) => violations.Add(new OperationViolation(category, rule));

        if (ctx.AttemptId is null)
        {
            Add(OperationViolationCategory.MissingOrMalformedContext, "context.attemptId.missing");
        }

        if (ctx.Result is null)
        {
            Add(OperationViolationCategory.MissingOrMalformedContext, "context.result.missing");
        }

        if (ctx.CompletedAt is null)
        {
            Add(OperationViolationCategory.MissingOrMalformedContext, "context.completedAt.missing");
        }

        if (operation.ActiveAttempt is null)
        {
            Add(OperationViolationCategory.AttemptSequencing, "attempt.noneActive");
        }
        else if (ctx.AttemptId is not null && !ctx.AttemptId.Equals(operation.ActiveAttempt.Id))
        {
            Add(OperationViolationCategory.AttemptSequencing, "attempt.id.mismatch");
        }

        if (violations.Count > 0)
        {
            return new OperationRejected(violations);
        }

        var active = operation.ActiveAttempt!;
        var finished = new CompletedOperationAttempt(active.Id, active.ExecutionAttemptId, active.StartedAt, ctx.CompletedAt!.Value, ctx.Result!);
        var result = new Operation(operation.TaskId, operation.Id, [.. operation.CompletedAttempts, finished], null, operation.Reconciliations);

        RequiredTaskTransition? required = ctx.Result!.IsUnknownOutcome
            ? new RequiredTaskTransition(TaskState.Running, TaskState.Waiting, WaitReason.OutcomeReconciliation)
            : null;

        var facts = new List<CoreFact>
        {
            new OperationAttemptConcluded(operation.TaskId, ctx.CompletedAt.Value, operation.Id, active.Id, active.ExecutionAttemptId, ctx.Result!.Classification),
        };
        if (ctx.Result!.IsUnknownOutcome)
        {
            facts.Add(new UnknownOutcomeRecorded(operation.TaskId, ctx.CompletedAt.Value, operation.Id, active.Id));
        }

        return new OperationAccepted(result, OperationChange.AttemptCompleted, ctx.CompletedAt.Value, required, facts);
    }

    /// <summary>
    /// Records the result of an Outcome Reconciliation carried out elsewhere. A resolving disposition resolves the
    /// unknown outcome (success confirmed, safe to execute again, or terminal); Unresolved keeps the Operation blocked.
    /// </summary>
    public static OperationDecision RecordReconciliation(Operation operation, ReconcileContext? context)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var ctx = context ?? ReconcileContext.Empty;

        var sanity = operation.Validate();
        if (sanity.Count > 0)
        {
            return new OperationRejected(sanity);
        }

        var violations = new List<OperationViolation>();

        void Add(OperationViolationCategory category, string rule) => violations.Add(new OperationViolation(category, rule));

        if (ctx.Disposition is null)
        {
            Add(OperationViolationCategory.MissingOrMalformedContext, "context.disposition.missing");
        }
        else if (!ReconciliationDisposition.IsCanonical(ctx.Disposition.Disposition) || ctx.Disposition.Reference is null)
        {
            Add(OperationViolationCategory.MissingOrMalformedContext, "context.disposition.undefined");
        }

        if (ctx.ReconciledAt is null)
        {
            Add(OperationViolationCategory.MissingOrMalformedContext, "context.reconciledAt.missing");
        }

        var last = operation.LastCompletedAttempt;
        if (last is null || !last.Result.IsUnknownOutcome)
        {
            Add(OperationViolationCategory.ReconciliationRestriction, "reconciliation.noUnknownOutcome");
        }
        else if (operation.ReconciliationOf(last.Id) is { Evidence.Disposition.IsResolving: true })
        {
            Add(OperationViolationCategory.ReconciliationRestriction, "reconciliation.alreadyResolved");
        }

        if (violations.Count > 0)
        {
            return new OperationRejected(violations);
        }

        var record = new OperationReconciliation(last!.Id, ctx.Disposition!, ctx.ReconciledAt!.Value);
        var records = operation.Reconciliations.Where(existing => !existing.AttemptId.Equals(last.Id)).Append(record);
        var result = new Operation(operation.TaskId, operation.Id, operation.CompletedAttempts, null, records);
        CoreFact[] facts =
        [
            new OutcomeReconciliationRecorded(operation.TaskId, ctx.ReconciledAt.Value, operation.Id, last.Id, ctx.Disposition!.Disposition),
        ];
        return new OperationAccepted(result, OperationChange.ReconciliationRecorded, ctx.ReconciledAt.Value, null, facts);
    }

    private static OperationRejected Reject(OperationViolationCategory category, string rule) =>
        new([new OperationViolation(category, rule)]);
}