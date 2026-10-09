using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Core.Tests;

public sealed class OperationAttemptTests
{
    // ---- the hierarchy and the first attempt --------------------------------------------------

    [Fact]
    public void A_new_operation_belongs_to_a_task_and_has_no_attempts()
    {
        var operation = OpFx.Fresh();

        Assert.Equal(Fixtures.TaskIdentity, operation.TaskId);
        Assert.Equal(OpFx.OperationIdentity, operation.Id);
        Assert.Empty(operation.CompletedAttempts);
        Assert.Null(operation.ActiveAttempt);
        Assert.Null(operation.LastResult);
        Assert.False(operation.IsSucceeded);
        Assert.False(operation.IsTerminallyFailed);
        Assert.False(operation.HasUnresolvedUnknownOutcome);
        Assert.Empty(operation.Validate());
    }

    [Fact]
    public void The_first_attempt_starts_and_records_the_task_execution_attempt_it_runs_under()
    {
        var operation = OpFx.Fresh();
        var task = OpFx.RunningTask("attempt-2");

        var accepted = OpFx.AssertAccepted(OpFx.Start(operation, task, OpFx.StartContext("oa-1", "attempt-2", at: 111)));

        var active = accepted.Result.ActiveAttempt!;
        Assert.Equal(OpFx.OpAttempt("oa-1"), active.Id);
        Assert.Equal(Fixtures.Attempt("attempt-2"), active.ExecutionAttemptId);
        Assert.Equal(new Timestamp(111), active.StartedAt);
        Assert.Equal(OperationChange.AttemptStarted, accepted.Change);
        Assert.Equal(new Timestamp(111), accepted.OccurredAt);
        Assert.False(accepted.RequiresOutcomeReconciliation);
        Assert.Null(accepted.RequiredTaskTransition);
        Assert.Equal(operation.Id, accepted.Result.Id);
        Assert.Empty(accepted.Result.CompletedAttempts);

        // Starting an attempt does not change the Task: it is still RUNNING under the same attempt and executor.
        Assert.Same(TaskState.Running, task.State);
        Assert.Equal(Fixtures.Attempt("attempt-2"), task.ActiveAttempt);
    }

    [Fact]
    public void Starting_an_attempt_does_not_change_task_state()
    {
        var task = OpFx.RunningTask();
        var before = task with { };

        OpFx.Started(OpFx.Fresh(), "oa-1");
        OpFx.AssertAccepted(OpFx.Start(OpFx.Fresh(), task, OpFx.StartContext("oa-1")));

        Assert.Equal(before, task);
    }

    // ---- sequencing, identity -----------------------------------------------------------------

    [Fact]
    public void Only_one_attempt_may_be_active_at_a_time()
    {
        var running = OpFx.Started(OpFx.Fresh(), "oa-1");

        OpFx.AssertRejected(
            OpFx.Start(running, OpFx.RunningTask(), OpFx.StartContext("oa-2")),
            OperationViolationCategory.AttemptSequencing,
            "attempt.alreadyActive");
    }

    [Fact]
    public void An_attempt_identity_already_used_by_the_operation_is_rejected_whether_finished_or_active()
    {
        var afterTransient = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.TransientFailure));
        OpFx.AssertRejected(
            OpFx.Start(afterTransient, OpFx.RunningTask(), OpFx.StartContext("oa-1").WithSafeRetry()),
            OperationViolationCategory.AttemptSequencing,
            "attempt.id.duplicate");

        var active = OpFx.Started(OpFx.Fresh(), "oa-1");
        var rejected = OpFx.AssertRejected(
            OpFx.Start(active, OpFx.RunningTask(), OpFx.StartContext("oa-1")),
            OperationViolationCategory.AttemptSequencing,
            "attempt.id.duplicate");
        Assert.Contains(rejected.Violations, v => v.Rule == "attempt.alreadyActive");
    }

    [Fact]
    public void The_same_attempt_identity_may_be_used_by_different_operations()
    {
        var first = OpFx.Started(OpFx.Fresh("op-a"), "oa-1");
        var second = OpFx.Started(OpFx.Fresh("op-b"), "oa-1");

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.ActiveAttempt!.Id, second.ActiveAttempt!.Id);
    }

    [Fact]
    public void A_new_logical_intent_is_a_new_operation_and_core_does_not_relate_them()
    {
        var first = OpFx.AfterFirstAttempt(OpFx.Success());
        var another = OpFx.Fresh("op-2");

        // The first Operation is closed; a different logical intent is simply another Operation with its own attempts.
        OpFx.AssertRejected(OpFx.Start(first, OpFx.RunningTask(), OpFx.StartContext("oa-2")), OperationViolationCategory.OperationClosed);
        var started = OpFx.Started(another, "oa-1");
        Assert.Equal(OperationId.Create("op-2"), started.Id);
        Assert.Empty(started.CompletedAttempts);
    }

    // ---- retry: same operation, new attempt ---------------------------------------------------

    [Fact]
    public void A_retry_inside_the_same_task_execution_attempt_keeps_the_operation_and_gets_a_new_attempt_identity()
    {
        var task = OpFx.RunningTask("attempt-2");
        var afterFirst = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.TransientFailure));

        var retried = OpFx.Started(afterFirst, "oa-2", "attempt-2", task, safeRetry: true);

        Assert.Equal(afterFirst.Id, retried.Id);
        Assert.Equal(OpFx.OpAttempt("oa-1"), retried.CompletedAttempts[0].Id);
        Assert.Equal(OpFx.OpAttempt("oa-2"), retried.ActiveAttempt!.Id);
        Assert.NotEqual(retried.CompletedAttempts[0].Id, retried.ActiveAttempt.Id);

        // Both tries ran under the same Task Execution Attempt, and the Task needed no state change.
        Assert.Equal(retried.CompletedAttempts[0].ExecutionAttemptId, retried.ActiveAttempt.ExecutionAttemptId);
        Assert.Same(TaskState.Running, task.State);
    }

    [Fact]
    public void An_operation_may_continue_across_a_new_task_execution_attempt()
    {
        var afterFirst = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.TransientFailure));
        Assert.Equal(Fixtures.Attempt("attempt-2"), afterFirst.CompletedAttempts[0].ExecutionAttemptId);

        // The Task ended attempt-2 and later began attempt-5.
        var laterTask = OpFx.RunningTask("attempt-5");
        var continued = OpFx.Started(afterFirst, "oa-2", "attempt-5", laterTask, safeRetry: true);

        Assert.Equal(afterFirst.Id, continued.Id);
        Assert.Equal(Fixtures.Attempt("attempt-2"), continued.CompletedAttempts[0].ExecutionAttemptId);
        Assert.Equal(Fixtures.Attempt("attempt-5"), continued.ActiveAttempt!.ExecutionAttemptId);
    }

    [Fact]
    public void Every_concrete_try_has_a_new_attempt_identity_under_one_operation_identity()
    {
        var operation = OpFx.Fresh();
        for (var index = 1; index <= 6; index++)
        {
            var id = $"oa-{index}";
            operation = OpFx.Started(operation, id, "attempt-2", safeRetry: index > 1);
            operation = OpFx.Completed(operation, id, OpFx.Failed(FailureClass.TransientFailure));
        }

        Assert.Equal(6, operation.CompletedAttempts.Length);
        Assert.Equal(6, operation.CompletedAttempts.Select(a => a.Id).Distinct().Count());
        Assert.Equal(OpFx.OperationIdentity, operation.Id);
        Assert.Null(operation.ActiveAttempt);
        Assert.Equal(
            Enumerable.Range(1, 6).Select(i => OpFx.OpAttempt($"oa-{i}")).ToArray(),
            operation.CompletedAttempts.Select(a => a.Id).ToArray());
        Assert.Empty(operation.Validate());
    }

    // ---- the Task preconditions ---------------------------------------------------------------

    public static TheoryData<string> NonRunningStates()
    {
        var data = new TheoryData<string>();
        foreach (var state in TaskState.All.Where(state => !ReferenceEquals(state, TaskState.Running)))
        {
            data.Add(state.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(NonRunningStates))]
    public void An_attempt_cannot_start_unless_the_task_is_running(string stateName)
    {
        var task = Fixtures.Snapshot(Fixtures.State(stateName));

        OpFx.AssertRejected(
            OpFx.Start(OpFx.Fresh(), task, OpFx.StartContext("oa-1")),
            OperationViolationCategory.TaskPreconditionNotMet,
            "task.notRunning");
    }

    [Fact]
    public void The_supplied_execution_attempt_must_be_the_tasks_active_one()
    {
        var task = OpFx.RunningTask("attempt-5");

        OpFx.AssertRejected(
            OpFx.Start(OpFx.Fresh(), task, OpFx.StartContext("oa-1", "attempt-2")),
            OperationViolationCategory.ExecutionAttemptMismatch,
            "executionAttempt.mismatch");

        // An attempt the Task already ended is not the active one either.
        OpFx.AssertRejected(
            OpFx.Start(OpFx.Fresh(), task, OpFx.StartContext("oa-1", "ended-1")),
            OperationViolationCategory.ExecutionAttemptMismatch);
    }

    [Fact]
    public void The_task_must_be_the_operations_task_and_internally_consistent()
    {
        var otherTask = new TaskSnapshot(TaskId.Create("task-other"), TaskState.Running, null, Fixtures.Executor(), Fixtures.Attempt("attempt-2"), null);
        OpFx.AssertRejected(
            OpFx.Start(OpFx.Fresh(), otherTask, OpFx.StartContext("oa-1")),
            OperationViolationCategory.TaskPreconditionNotMet,
            "task.mismatch");

        var inconsistent = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Running, null, null, null, null);
        OpFx.AssertRejected(
            OpFx.Start(OpFx.Fresh(), inconsistent, OpFx.StartContext("oa-1")),
            OperationViolationCategory.TaskPreconditionNotMet,
            "task.inconsistent");
    }

    [Fact]
    public void Each_missing_start_context_item_is_rejected()
    {
        var valid = OpFx.StartContext("oa-1");
        var cases = new (StartAttemptContext Context, string Rule)[]
        {
            (valid with { NewAttemptId = null }, "context.attemptId.missing"),
            (valid with { ExecutionAttemptId = null }, "context.executionAttemptId.missing"),
            (valid with { StartedAt = null }, "context.startedAt.missing"),
        };

        foreach (var (context, rule) in cases)
        {
            OpFx.AssertRejected(OpFx.Start(OpFx.Fresh(), OpFx.RunningTask(), context), OperationViolationCategory.MissingOrMalformedContext, rule);
        }

        OpFx.AssertRejected(OpFx.Start(OpFx.Fresh(), OpFx.RunningTask(), null), OperationViolationCategory.MissingOrMalformedContext);
    }

    // ---- completing an attempt ----------------------------------------------------------------

    [Fact]
    public void Completing_preserves_the_identities_the_result_and_both_times_and_clears_the_active_attempt()
    {
        var started = OpFx.AssertAccepted(OpFx.Start(OpFx.Fresh(), OpFx.RunningTask("attempt-9"), OpFx.StartContext("oa-1", "attempt-9", at: 10))).Result;
        var produced = ExecutionResult.Success([ProducedReference.Create("artifact-1")], ExternalEffectStatus.Create("applied"));

        var accepted = OpFx.AssertAccepted(OpFx.Complete(started, OpFx.CompleteContext("oa-1", produced, at: 20)));

        var finished = Assert.Single(accepted.Result.CompletedAttempts);
        Assert.Equal(OpFx.OpAttempt("oa-1"), finished.Id);
        Assert.Equal(Fixtures.Attempt("attempt-9"), finished.ExecutionAttemptId);
        Assert.Equal(new Timestamp(10), finished.StartedAt);
        Assert.Equal(new Timestamp(20), finished.CompletedAt);
        Assert.Equal(produced, finished.Result);
        Assert.Null(accepted.Result.ActiveAttempt);
        Assert.Equal(OperationChange.AttemptCompleted, accepted.Change);
        Assert.Equal(new Timestamp(20), accepted.OccurredAt);
        Assert.Equal(produced, accepted.Result.LastResult);
    }

    [Fact]
    public void Only_the_active_attempt_can_be_completed()
    {
        var idle = OpFx.Fresh();
        OpFx.AssertRejected(
            OpFx.Complete(idle, OpFx.CompleteContext("oa-1", OpFx.Success())),
            OperationViolationCategory.AttemptSequencing,
            "attempt.noneActive");

        var active = OpFx.Started(OpFx.Fresh(), "oa-1");
        OpFx.AssertRejected(
            OpFx.Complete(active, OpFx.CompleteContext("oa-other", OpFx.Success())),
            OperationViolationCategory.AttemptSequencing,
            "attempt.id.mismatch");

        // An already finished attempt cannot be completed again.
        var finished = OpFx.Completed(active, "oa-1", OpFx.Failed(FailureClass.TransientFailure));
        OpFx.AssertRejected(
            OpFx.Complete(finished, OpFx.CompleteContext("oa-1", OpFx.Success())),
            OperationViolationCategory.AttemptSequencing,
            "attempt.noneActive");
    }

    [Fact]
    public void Each_missing_completion_context_item_is_rejected()
    {
        var active = OpFx.Started(OpFx.Fresh(), "oa-1");
        var valid = OpFx.CompleteContext("oa-1", OpFx.Success());
        var cases = new (CompleteAttemptContext Context, string Rule)[]
        {
            (valid with { AttemptId = null }, "context.attemptId.missing"),
            (valid with { Result = null }, "context.result.missing"),
            (valid with { CompletedAt = null }, "context.completedAt.missing"),
        };

        foreach (var (context, rule) in cases)
        {
            OpFx.AssertRejected(OpFx.Complete(active, context), OperationViolationCategory.MissingOrMalformedContext, rule);
        }

        OpFx.AssertRejected(OpFx.Complete(active, null), OperationViolationCategory.MissingOrMalformedContext);
    }

    [Fact]
    public void Completion_needs_no_task_because_a_result_can_arrive_after_the_task_left_running()
    {
        var parameters = typeof(OperationExecution).GetMethod(nameof(OperationExecution.CompleteAttempt))!.GetParameters();

        Assert.DoesNotContain(parameters, p => p.ParameterType == typeof(TaskSnapshot));
        Assert.Contains(typeof(OperationExecution).GetMethod(nameof(OperationExecution.StartAttempt))!.GetParameters(), p => p.ParameterType == typeof(TaskSnapshot));
    }
}