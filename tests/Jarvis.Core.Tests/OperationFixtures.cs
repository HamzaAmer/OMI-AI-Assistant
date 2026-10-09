using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

/// <summary>Shared data and checked wrappers for Operation tests. Every wrapper proves its inputs were not changed.</summary>
internal static class OpFx
{
    public static readonly OperationId OperationIdentity = OperationId.Create("op-1");

    public static Operation Fresh(string id = "op-1") => Operation.Create(Fixtures.TaskIdentity, OperationId.Create(id));

    /// <summary>A RUNNING Task whose active Task Execution Attempt is the given identity.</summary>
    public static TaskSnapshot RunningTask(string activeAttempt = "attempt-2") =>
        new(Fixtures.TaskIdentity, TaskState.Running, null, Fixtures.Executor(), Fixtures.Attempt(activeAttempt), [Fixtures.Attempt("ended-1")]);

    public static OperationAttemptId OpAttempt(string value) => OperationAttemptId.Create(value);

    public static StartAttemptContext StartContext(string attemptId, string executionAttempt = "attempt-2", long at = 100) => new()
    {
        NewAttemptId = OpAttempt(attemptId),
        ExecutionAttemptId = Fixtures.Attempt(executionAttempt),
        StartedAt = new Timestamp(at),
    };

    public static StartAttemptContext WithSafeRetry(this StartAttemptContext context) => context with { SafeRetryEvidence = Fixtures.Evidence("safe-retry") };

    public static StartAttemptContext WithPolicyEligibility(this StartAttemptContext context) =>
        context with { PolicyRetryEligibilityEvidence = Fixtures.Evidence("policy-eligibility") };

    public static CompleteAttemptContext CompleteContext(string attemptId, ExecutionResult result, long at = 200) => new()
    {
        AttemptId = OpAttempt(attemptId),
        Result = result,
        CompletedAt = new Timestamp(at),
    };

    public static ReconcileContext ReconcileContext(ReconciliationDisposition disposition, long at = 300) => new()
    {
        Disposition = new ReconciliationDispositionEvidence(disposition, Fixtures.Evidence("reconciliation")),
        ReconciledAt = new Timestamp(at),
    };

    public static ExecutionResult Success() => ExecutionResult.Success();

    public static ExecutionResult Failed(FailureClass failureClass) => ExecutionResult.Classified(failureClass);

    // ---- checked calls -----------------------------------------------------------------------

    public static OperationDecision Start(Operation operation, TaskSnapshot task, StartAttemptContext? context)
    {
        var operationBefore = operation with { };
        var taskBefore = task with { };
        var decision = OperationExecution.StartAttempt(operation, task, context);
        Assert.Equal(operationBefore, operation);
        Assert.Equal(taskBefore, task);
        Assert.Same(taskBefore.State, task.State);
        return decision;
    }

    public static OperationDecision Complete(Operation operation, CompleteAttemptContext? context)
    {
        var before = operation with { };
        var decision = OperationExecution.CompleteAttempt(operation, context);
        Assert.Equal(before, operation);
        return decision;
    }

    public static OperationDecision Reconcile(Operation operation, ReconcileContext? context)
    {
        var before = operation with { };
        var decision = OperationExecution.RecordReconciliation(operation, context);
        Assert.Equal(before, operation);
        return decision;
    }

    public static OperationAccepted AssertAccepted(OperationDecision decision)
    {
        var accepted = Assert.IsType<OperationAccepted>(decision);
        Assert.True(accepted.IsAccepted);
        Assert.Empty(accepted.Result.Validate());
        return accepted;
    }

    public static OperationRejected AssertRejected(OperationDecision decision, OperationViolationCategory category, string? rule = null)
    {
        var rejected = Assert.IsType<OperationRejected>(decision);
        Assert.False(rejected.IsAccepted);
        Assert.NotEmpty(rejected.Violations);
        Assert.Equal(category, rejected.PrimaryCategory);
        if (rule is not null)
        {
            Assert.Contains(rejected.Violations, v => v.Category == category && v.Rule == rule);
        }

        return rejected;
    }

    // ---- accepted-step helpers ----------------------------------------------------------------

    public static Operation Started(Operation operation, string attemptId, string executionAttempt = "attempt-2", TaskSnapshot? task = null, bool safeRetry = false, bool policyEligibility = false)
    {
        var context = StartContext(attemptId, executionAttempt);
        if (safeRetry)
        {
            context = context.WithSafeRetry();
        }

        if (policyEligibility)
        {
            context = context.WithPolicyEligibility();
        }

        return AssertAccepted(Start(operation, task ?? RunningTask(executionAttempt), context)).Result;
    }

    public static Operation Completed(Operation operation, string attemptId, ExecutionResult result) =>
        AssertAccepted(Complete(operation, CompleteContext(attemptId, result))).Result;

    public static Operation Reconciled(Operation operation, ReconciliationDisposition disposition) =>
        AssertAccepted(Reconcile(operation, ReconcileContext(disposition))).Result;

    /// <summary>An Operation whose first attempt "oa-1" finished with the given result.</summary>
    public static Operation AfterFirstAttempt(ExecutionResult result) =>
        Completed(Started(Fresh(), "oa-1"), "oa-1", result);
}