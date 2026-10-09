using Jarvis.Core.Failure;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

public sealed class OperationReconciliationTests
{
    private static Operation Unknown() => OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.UnknownOutcome));

    // ---- recording an unknown outcome --------------------------------------------------------

    [Fact]
    public void An_unknown_outcome_blocks_the_operation_and_states_the_required_task_transition_as_data()
    {
        var active = OpFx.Started(OpFx.Fresh(), "oa-1");

        var accepted = OpFx.AssertAccepted(OpFx.Complete(active, OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome))));

        Assert.True(accepted.RequiresOutcomeReconciliation);
        Assert.Equal(
            new RequiredTaskTransition(TaskState.Running, TaskState.Waiting, WaitReason.OutcomeReconciliation),
            accepted.RequiredTaskTransition);
        Assert.True(accepted.Result.HasUnresolvedUnknownOutcome);
        Assert.False(accepted.Result.IsSucceeded);
        Assert.False(accepted.Result.IsTerminallyFailed);
        Assert.Null(accepted.Result.ActiveAttempt);
        OpFx.AssertRejected(OpFx.Start(accepted.Result, OpFx.RunningTask(), OpFx.StartContext("oa-2")), OperationViolationCategory.UnresolvedUnknownOutcome);
    }

    [Fact]
    public void No_other_result_requires_outcome_reconciliation()
    {
        foreach (var result in new[]
                 {
                     OpFx.Success(),
                     OpFx.Failed(FailureClass.TransientFailure),
                     OpFx.Failed(FailureClass.PolicyFailure),
                     OpFx.Failed(FailureClass.PermanentFailure),
                 })
        {
            var active = OpFx.Started(OpFx.Fresh(), "oa-1");
            var accepted = OpFx.AssertAccepted(OpFx.Complete(active, OpFx.CompleteContext("oa-1", result)));

            Assert.False(accepted.RequiresOutcomeReconciliation);
            Assert.Null(accepted.RequiredTaskTransition);
            Assert.False(accepted.Result.HasUnresolvedUnknownOutcome);
        }
    }

    [Fact]
    public void The_required_task_transition_is_one_the_task_lifecycle_accepts_but_core_never_applies_it()
    {
        var task = OpFx.RunningTask();
        var accepted = OpFx.AssertAccepted(
            OpFx.Complete(OpFx.Started(OpFx.Fresh(), "oa-1"), OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome))));
        var required = accepted.RequiredTaskTransition!;

        // The Operation decision left the Task untouched.
        Assert.Same(TaskState.Running, task.State);
        Assert.NotNull(task.Executor);

        // The application layer requests the transition; the lifecycle accepts it.
        var context = Fixtures.ValidContext(task, required.To) with { WaitReason = required.WaitReason };
        var waiting = Fixtures.AssertAccepted(Fixtures.Decide(task, required.To, context)).Result;

        Assert.Same(TaskState.Waiting, waiting.State);
        Assert.True(waiting.WaitReason!.IsOutcomeReconciliation);
        Assert.Null(waiting.Executor);
        Assert.True(accepted.Result.HasUnresolvedUnknownOutcome);
    }

    // ---- dispositions ---------------------------------------------------------------------

    [Fact]
    public void A_confirmed_previous_success_resolves_the_operation_as_successful()
    {
        var accepted = OpFx.AssertAccepted(OpFx.Reconcile(Unknown(), OpFx.ReconcileContext(ReconciliationDisposition.ConfirmedPreviousSuccess, at: 777)));

        Assert.Equal(OperationChange.ReconciliationRecorded, accepted.Change);
        Assert.Equal(new Timestamp(777), accepted.OccurredAt);
        Assert.False(accepted.RequiresOutcomeReconciliation);
        Assert.True(accepted.Result.IsSucceeded);
        Assert.False(accepted.Result.HasUnresolvedUnknownOutcome);
        OpFx.AssertRejected(
            OpFx.Start(accepted.Result, OpFx.RunningTask(), OpFx.StartContext("oa-2")),
            OperationViolationCategory.OperationClosed,
            "operation.succeeded");
    }

    [Fact]
    public void A_safe_further_execution_makes_the_next_attempt_eligible_without_further_evidence()
    {
        var reconciled = OpFx.Reconciled(Unknown(), ReconciliationDisposition.SafeFurtherExecution);

        Assert.True(reconciled.IsSafeToRetryAfterReconciliation);
        Assert.False(reconciled.HasUnresolvedUnknownOutcome);
        Assert.False(reconciled.IsSucceeded);

        var retried = OpFx.Started(reconciled, "oa-2");

        Assert.Equal(reconciled.Id, retried.Id);
        Assert.Equal(OpFx.OpAttempt("oa-2"), retried.ActiveAttempt!.Id);
        Assert.Single(retried.CompletedAttempts);
    }

    [Fact]
    public void A_terminal_unrecoverable_result_resolves_the_operation_terminally()
    {
        var reconciled = OpFx.Reconciled(Unknown(), ReconciliationDisposition.TerminalUnrecoverableResult);

        Assert.True(reconciled.IsTerminallyFailed);
        Assert.False(reconciled.HasUnresolvedUnknownOutcome);
        OpFx.AssertRejected(
            OpFx.Start(reconciled, OpFx.RunningTask(), OpFx.StartContext("oa-2").WithSafeRetry().WithPolicyEligibility()),
            OperationViolationCategory.OperationClosed,
            "operation.terminallyFailed");
    }

    [Fact]
    public void An_unresolved_disposition_keeps_the_operation_blocked_and_can_be_replaced_later()
    {
        var stillUnknown = OpFx.Reconciled(Unknown(), ReconciliationDisposition.Unresolved);

        Assert.True(stillUnknown.HasUnresolvedUnknownOutcome);
        OpFx.AssertRejected(
            OpFx.Start(stillUnknown, OpFx.RunningTask(), OpFx.StartContext("oa-2").WithSafeRetry().WithPolicyEligibility()),
            OperationViolationCategory.UnresolvedUnknownOutcome);

        // Recording "unresolved" again is allowed and does not accumulate records.
        var again = OpFx.Reconciled(stillUnknown, ReconciliationDisposition.Unresolved);
        Assert.Single(again.Reconciliations);

        // A later resolving disposition replaces it.
        var resolved = OpFx.Reconciled(again, ReconciliationDisposition.SafeFurtherExecution);
        Assert.Single(resolved.Reconciliations);
        Assert.False(resolved.HasUnresolvedUnknownOutcome);
        OpFx.AssertAccepted(OpFx.Start(resolved, OpFx.RunningTask(), OpFx.StartContext("oa-2")));
    }

    [Fact]
    public void A_resolved_unknown_outcome_cannot_be_reconciled_again()
    {
        foreach (var resolving in new[]
                 {
                     ReconciliationDisposition.ConfirmedPreviousSuccess,
                     ReconciliationDisposition.SafeFurtherExecution,
                     ReconciliationDisposition.TerminalUnrecoverableResult,
                 })
        {
            var resolved = OpFx.Reconciled(Unknown(), resolving);

            OpFx.AssertRejected(
                OpFx.Reconcile(resolved, OpFx.ReconcileContext(ReconciliationDisposition.Unresolved)),
                OperationViolationCategory.ReconciliationRestriction,
                "reconciliation.alreadyResolved");
        }
    }

    [Fact]
    public void Reconciliation_applies_only_to_an_unknown_outcome()
    {
        ExecutionResult?[] results = [null, OpFx.Success(), OpFx.Failed(FailureClass.TransientFailure), OpFx.Failed(FailureClass.PolicyFailure), OpFx.Failed(FailureClass.PermanentFailure)];

        foreach (var result in results)
        {
            var operation = result is null ? OpFx.Fresh() : OpFx.AfterFirstAttempt(result);
            OpFx.AssertRejected(
                OpFx.Reconcile(operation, OpFx.ReconcileContext(ReconciliationDisposition.SafeFurtherExecution)),
                OperationViolationCategory.ReconciliationRestriction,
                "reconciliation.noUnknownOutcome");
        }
    }

    [Fact]
    public void Each_missing_or_undefined_reconciliation_context_item_is_rejected()
    {
        var valid = OpFx.ReconcileContext(ReconciliationDisposition.SafeFurtherExecution);
        var forged = new ReconciliationDispositionEvidence(Fixtures.Forge<ReconciliationDisposition>(), Fixtures.Evidence("x"));

        OpFx.AssertRejected(OpFx.Reconcile(Unknown(), valid with { Disposition = null }), OperationViolationCategory.MissingOrMalformedContext, "context.disposition.missing");
        OpFx.AssertRejected(OpFx.Reconcile(Unknown(), valid with { ReconciledAt = null }), OperationViolationCategory.MissingOrMalformedContext, "context.reconciledAt.missing");
        OpFx.AssertRejected(OpFx.Reconcile(Unknown(), valid with { Disposition = forged }), OperationViolationCategory.MissingOrMalformedContext, "context.disposition.undefined");
        OpFx.AssertRejected(OpFx.Reconcile(Unknown(), null), OperationViolationCategory.MissingOrMalformedContext);
    }

    [Fact]
    public void After_a_safe_reconciliation_the_next_failure_needs_its_own_evidence_again()
    {
        var reconciled = OpFx.Reconciled(Unknown(), ReconciliationDisposition.SafeFurtherExecution);
        var failedAgain = OpFx.Completed(OpFx.Started(reconciled, "oa-2"), "oa-2", OpFx.Failed(FailureClass.TransientFailure));

        // The reconciliation covered the unknown attempt only; the new transient failure is judged on its own.
        OpFx.AssertRejected(
            OpFx.Start(failedAgain, OpFx.RunningTask(), OpFx.StartContext("oa-3")),
            OperationViolationCategory.RetryNotEligible,
            "retry.transient.safeContext.missing");
        OpFx.AssertAccepted(OpFx.Start(failedAgain, OpFx.RunningTask(), OpFx.StartContext("oa-3").WithSafeRetry()));
    }

    [Fact]
    public void A_second_unknown_outcome_blocks_again_and_both_reconciliations_are_kept()
    {
        var reconciled = OpFx.Reconciled(Unknown(), ReconciliationDisposition.SafeFurtherExecution);
        var unknownAgain = OpFx.Completed(OpFx.Started(reconciled, "oa-2"), "oa-2", OpFx.Failed(FailureClass.UnknownOutcome));

        Assert.True(unknownAgain.HasUnresolvedUnknownOutcome);
        OpFx.AssertRejected(OpFx.Start(unknownAgain, OpFx.RunningTask(), OpFx.StartContext("oa-3")), OperationViolationCategory.UnresolvedUnknownOutcome);

        var resolvedAgain = OpFx.Reconciled(unknownAgain, ReconciliationDisposition.ConfirmedPreviousSuccess);
        Assert.Equal(2, resolvedAgain.Reconciliations.Length);
        Assert.True(resolvedAgain.IsSucceeded);
        Assert.Empty(resolvedAgain.Validate());
    }

    [Fact]
    public void Reconciliation_is_one_shared_concept_in_a_neutral_namespace()
    {
        Assert.Equal("Jarvis.Core.Reconciliation", typeof(ReconciliationDisposition).Namespace);
        Assert.Equal(typeof(ReconciliationDispositionEvidence), typeof(TransitionContext).GetProperty("ReconciliationDisposition")!.PropertyType);
        Assert.Equal(typeof(ReconciliationDispositionEvidence), typeof(ReconcileContext).GetProperty("Disposition")!.PropertyType);
        Assert.Equal(typeof(ReconciliationDispositionEvidence), typeof(OperationReconciliation).GetProperty("Evidence")!.PropertyType);
    }
}