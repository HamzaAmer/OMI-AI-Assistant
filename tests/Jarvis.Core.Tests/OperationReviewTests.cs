using Jarvis.Core.Failure;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

/// <summary>Final-review guarantees of the Operation model: the mandatory Unknown Outcome requirement, in-flight attempts, retry across Task Execution Attempts, and unordered clocks.</summary>
public sealed class OperationReviewTests
{
    private static readonly RequiredTaskTransition OutcomeReconciliationRequirement =
        new(TaskState.Running, TaskState.Waiting, WaitReason.OutcomeReconciliation);

    /// <summary>Operations with an attempt in flight, reached in every way an attempt can start.</summary>
    private static IEnumerable<(string Name, Operation Active)> ActiveScenarios()
    {
        yield return ("first attempt", OpFx.Started(OpFx.Fresh(), "oa-1"));
        yield return ("another operation", OpFx.Started(OpFx.Fresh("op-77"), "oa-1"));
        yield return ("retry after transient", OpFx.Started(OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.TransientFailure)), "oa-2", safeRetry: true));
        yield return ("retry after policy", OpFx.Started(OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.PolicyFailure)), "oa-2", policyEligibility: true));
        yield return (
            "retry in a new task execution attempt",
            OpFx.Started(OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.TransientFailure)), "oa-2", "attempt-5", OpFx.RunningTask("attempt-5"), safeRetry: true));
        yield return (
            "after a safe reconciliation",
            OpFx.Started(OpFx.Reconciled(OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.UnknownOutcome)), ReconciliationDisposition.SafeFurtherExecution), "oa-2"));
    }

    private static string ActiveId(Operation operation) => operation.ActiveAttempt!.Id.Value;

    // ---- 1. the mandatory Unknown Outcome requirement ------------------------------------------

    [Fact]
    public void Every_accepted_unknown_outcome_completion_produces_exactly_the_outcome_reconciliation_requirement()
    {
        ExecutionResult[] unknownResults =
        [
            ExecutionResult.Classified(FailureClass.UnknownOutcome),
            ExecutionResult.Classified(FailureClass.UnknownOutcome, [ProducedReference.Create("partial-artifact")]),
            ExecutionResult.Classified(FailureClass.UnknownOutcome, null, ExternalEffectStatus.Create("effect-unconfirmed")),
            ExecutionResult.Classified(FailureClass.UnknownOutcome, [ProducedReference.Create("a"), ProducedReference.Create("b")], ExternalEffectStatus.Create("x")),
        ];

        var checkedCases = 0;
        foreach (var (name, active) in ActiveScenarios())
        {
            foreach (var result in unknownResults)
            {
                foreach (var at in new long[] { 1, 200, -5 })
                {
                    var accepted = OpFx.AssertAccepted(OpFx.Complete(active, OpFx.CompleteContext(ActiveId(active), result, at)));

                    Assert.True(accepted.RequiresOutcomeReconciliation, name);
                    Assert.Equal(OutcomeReconciliationRequirement, accepted.RequiredTaskTransition);
                    Assert.Same(TaskState.Running, accepted.RequiredTaskTransition!.From);
                    Assert.Same(TaskState.Waiting, accepted.RequiredTaskTransition.To);
                    Assert.True(accepted.RequiredTaskTransition.WaitReason.IsOutcomeReconciliation);
                    Assert.True(accepted.Result.HasUnresolvedUnknownOutcome);
                    checkedCases++;
                }
            }
        }

        Assert.Equal(6 * 4 * 3, checkedCases);
    }

    [Fact]
    public void The_requirement_is_a_real_canonical_lifecycle_transition_the_lifecycle_accepts_for_a_running_task()
    {
        var required = OutcomeReconciliationRequirement;
        Assert.True(TaskLifecycle.IsCanonical(required.From, required.To));

        foreach (var attemptName in new[] { "attempt-2", "attempt-5", "attempt-99" })
        {
            var task = OpFx.RunningTask(attemptName);
            var context = Fixtures.ValidContext(task, required.To) with { WaitReason = required.WaitReason };
            var waiting = Fixtures.AssertAccepted(Fixtures.Decide(task, required.To, context)).Result;

            Assert.True(waiting.WaitReason!.IsOutcomeReconciliation);
            Assert.Null(waiting.Executor);
        }
    }

    [Fact]
    public void Results_that_are_not_unknown_never_produce_the_requirement()
    {
        ExecutionResult[] otherResults =
        [
            ExecutionResult.Success(),
            ExecutionResult.Success([ProducedReference.Create("artifact")], ExternalEffectStatus.Create("applied")),
            ExecutionResult.Classified(FailureClass.TransientFailure),
            ExecutionResult.Classified(FailureClass.PolicyFailure),
            ExecutionResult.Classified(FailureClass.PermanentFailure, [ProducedReference.Create("partial")]),
        ];

        foreach (var (name, active) in ActiveScenarios())
        {
            foreach (var result in otherResults)
            {
                var accepted = OpFx.AssertAccepted(OpFx.Complete(active, OpFx.CompleteContext(ActiveId(active), result)));

                Assert.False(accepted.RequiresOutcomeReconciliation, name);
                Assert.Null(accepted.RequiredTaskTransition);
                Assert.False(accepted.Result.HasUnresolvedUnknownOutcome);
            }
        }
    }

    [Fact]
    public void No_other_operation_decision_produces_the_requirement()
    {
        // Starting an attempt.
        var started = OpFx.AssertAccepted(OpFx.Start(OpFx.Fresh(), OpFx.RunningTask(), OpFx.StartContext("oa-1")));
        Assert.Null(started.RequiredTaskTransition);

        // Recording every kind of reconciliation, including on an unknown outcome.
        foreach (var disposition in ReconciliationDisposition.All)
        {
            var unknown = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.UnknownOutcome));
            var reconciled = OpFx.AssertAccepted(OpFx.Reconcile(unknown, OpFx.ReconcileContext(disposition)));

            Assert.False(reconciled.RequiresOutcomeReconciliation);
            Assert.Null(reconciled.RequiredTaskTransition);
        }
    }

    [Fact]
    public void A_refused_completion_produces_no_requirement_and_does_not_record_the_unknown_outcome()
    {
        var active = OpFx.Started(OpFx.Fresh(), "oa-1");

        var rejected = Assert.IsType<OperationRejected>(
            OpFx.Complete(active, OpFx.CompleteContext("wrong-attempt", OpFx.Failed(FailureClass.UnknownOutcome))));

        Assert.DoesNotContain(typeof(OperationRejected).GetProperties(), p => p.PropertyType == typeof(RequiredTaskTransition));
        Assert.NotEmpty(rejected.Violations);
        Assert.False(active.HasUnresolvedUnknownOutcome);
    }

    [Fact]
    public void Producing_the_requirement_never_changes_the_task_or_the_operations_dependence_on_it()
    {
        var task = OpFx.RunningTask();
        var before = task with { };
        var accepted = OpFx.AssertAccepted(
            OpFx.Complete(OpFx.Started(OpFx.Fresh(), "oa-1"), OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome))));

        Assert.True(accepted.RequiresOutcomeReconciliation);
        Assert.Equal(before, task);

        // The Operation stays blocked whether or not the application has yet applied the requirement.
        OpFx.AssertRejected(OpFx.Start(accepted.Result, task, OpFx.StartContext("oa-2")), OperationViolationCategory.UnresolvedUnknownOutcome);
    }

    // ---- 3. in-flight attempts outlive their Task Execution Attempt ---------------------------

    [Fact]
    public void An_in_flight_attempt_keeps_blocking_new_attempts_after_its_task_execution_attempt_ends()
    {
        var inFlight = OpFx.Started(OpFx.Fresh(), "oa-1", "attempt-2");
        Assert.Equal(Fixtures.Attempt("attempt-2"), inFlight.ActiveAttempt!.ExecutionAttemptId);

        // The Task ended attempt-2 and is RUNNING again under attempt-5.
        var later = OpFx.RunningTask("attempt-5");
        OpFx.AssertRejected(
            OpFx.Start(inFlight, later, OpFx.StartContext("oa-2", "attempt-5").WithSafeRetry().WithPolicyEligibility()),
            OperationViolationCategory.AttemptSequencing,
            "attempt.alreadyActive");

        // Core did nothing on its own: the same attempt is still active under the ended Task Execution Attempt.
        Assert.Equal(OpFx.OpAttempt("oa-1"), inFlight.ActiveAttempt.Id);
        Assert.Equal(Fixtures.Attempt("attempt-2"), inFlight.ActiveAttempt.ExecutionAttemptId);
        Assert.Empty(inFlight.CompletedAttempts);
        Assert.Empty(inFlight.Validate());
    }

    [Fact]
    public void An_in_flight_attempt_blocks_regardless_of_what_state_the_task_has_moved_to()
    {
        var inFlight = OpFx.Started(OpFx.Fresh(), "oa-1", "attempt-2");

        foreach (var state in TaskState.All.Where(state => !ReferenceEquals(state, TaskState.Running)))
        {
            var rejected = OpFx.AssertRejected(
                OpFx.Start(inFlight, Fixtures.Snapshot(state), OpFx.StartContext("oa-2")),
                OperationViolationCategory.TaskPreconditionNotMet);
            Assert.Contains(rejected.Violations, v => v.Rule == "attempt.alreadyActive");
        }
    }

    [Fact]
    public void An_unresolved_in_flight_attempt_can_still_be_completed_later_and_then_the_operation_continues()
    {
        var inFlight = OpFx.Started(OpFx.Fresh(), "oa-1", "attempt-2");

        // The result arrives only after the Task Execution Attempt that began the try is long gone.
        var completed = OpFx.AssertAccepted(OpFx.Complete(inFlight, OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.TransientFailure))));
        Assert.Equal(Fixtures.Attempt("attempt-2"), completed.Result.CompletedAttempts[0].ExecutionAttemptId);

        var continued = OpFx.Started(completed.Result, "oa-2", "attempt-9", OpFx.RunningTask("attempt-9"), safeRetry: true);
        Assert.Equal(Fixtures.Attempt("attempt-9"), continued.ActiveAttempt!.ExecutionAttemptId);
        Assert.Equal(inFlight.Id, continued.Id);
    }

    [Fact]
    public void An_in_flight_attempt_completed_as_unknown_after_its_parent_ended_blocks_until_reconciled()
    {
        var inFlight = OpFx.Started(OpFx.Fresh(), "oa-1", "attempt-2");
        var unknown = OpFx.AssertAccepted(OpFx.Complete(inFlight, OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome))));

        Assert.True(unknown.RequiresOutcomeReconciliation);
        OpFx.AssertRejected(
            OpFx.Start(unknown.Result, OpFx.RunningTask("attempt-5"), OpFx.StartContext("oa-2", "attempt-5").WithSafeRetry()),
            OperationViolationCategory.UnresolvedUnknownOutcome);
    }

    [Fact]
    public void Core_offers_no_automatic_completion_of_an_in_flight_attempt()
    {
        var methods = typeof(OperationExecution).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
            .Select(m => m.Name)
            .Order(StringComparer.Ordinal);

        // Registering, starting, completing and reconciling are the only operations; nothing times out, expires or auto-resolves.
        Assert.Equal(["CompleteAttempt", "RecordReconciliation", "Register", "StartAttempt"], methods);
    }

    // ---- 4. retry across Task Execution Attempts needs only identity + explicit evidence ------

    [Fact]
    public void Retry_across_task_execution_attempts_keeps_the_same_operation_and_still_needs_explicit_eligibility_evidence()
    {
        var afterTransient = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.TransientFailure));
        var laterTask = OpFx.RunningTask("attempt-5");

        OpFx.AssertRejected(
            OpFx.Start(afterTransient, laterTask, OpFx.StartContext("oa-2", "attempt-5")),
            OperationViolationCategory.RetryNotEligible,
            "retry.transient.safeContext.missing");

        var retried = OpFx.AssertAccepted(OpFx.Start(afterTransient, laterTask, OpFx.StartContext("oa-2", "attempt-5").WithSafeRetry())).Result;
        Assert.Equal(afterTransient.Id, retried.Id);
        Assert.Equal(afterTransient.TaskId, retried.TaskId);

        var afterPolicy = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.PolicyFailure));
        OpFx.AssertRejected(OpFx.Start(afterPolicy, laterTask, OpFx.StartContext("oa-2", "attempt-5")), OperationViolationCategory.RetryNotEligible);
        OpFx.AssertAccepted(OpFx.Start(afterPolicy, laterTask, OpFx.StartContext("oa-2", "attempt-5").WithPolicyEligibility()));
    }

    [Fact]
    public void Core_holds_no_target_or_parameter_data_so_it_cannot_infer_that_two_intents_are_equivalent()
    {
        string[] intentWords = ["Target", "Parameter", "Intent", "Resource", "Capability", "Action", "Payload", "Argument"];
        Type[] types =
            [typeof(Operation), typeof(StartAttemptContext), typeof(CompleteAttemptContext), typeof(ActiveOperationAttempt), typeof(CompletedOperationAttempt)];

        foreach (var type in types)
        {
            Assert.DoesNotContain(
                type.GetProperties().Select(p => p.Name),
                name => intentWords.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)));
        }
    }

    // ---- 5. timestamps are never ordered across clocks ----------------------------------------

    [Fact]
    public void Operation_times_are_recorded_as_supplied_and_never_ordered()
    {
        // The completion time is earlier than the start time, as can happen when different services' clocks disagree.
        var started = OpFx.AssertAccepted(OpFx.Start(OpFx.Fresh(), OpFx.RunningTask(), OpFx.StartContext("oa-1", at: 5000))).Result;
        var completed = OpFx.AssertAccepted(OpFx.Complete(started, OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.TransientFailure), at: 100)));

        var finished = completed.Result.CompletedAttempts[0];
        Assert.Equal(new Timestamp(5000), finished.StartedAt);
        Assert.Equal(new Timestamp(100), finished.CompletedAt);
        Assert.Equal(new Timestamp(100), completed.OccurredAt);

        // The next attempt may start "before" the previous one completed.
        var retried = OpFx.AssertAccepted(OpFx.Start(completed.Result, OpFx.RunningTask(), OpFx.StartContext("oa-2", at: 50).WithSafeRetry()));
        Assert.Equal(new Timestamp(50), retried.OccurredAt);

        // A reconciliation may carry any time at all.
        var unknown = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.UnknownOutcome));
        foreach (var at in new long[] { long.MinValue, -1, 0, 1, long.MaxValue })
        {
            var reconciled = OpFx.AssertAccepted(OpFx.Reconcile(unknown, OpFx.ReconcileContext(ReconciliationDisposition.Unresolved, at)));
            Assert.Equal(new Timestamp(at), reconciled.OccurredAt);
            Assert.Equal(new Timestamp(at), reconciled.Result.Reconciliations[0].ReconciledAt);
        }
    }
}