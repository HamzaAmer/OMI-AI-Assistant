using System.Reflection;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Core.Tests;

public sealed class TaskExecutionResultTests
{
    private static readonly TaskId Task1 = Fixtures.TaskIdentity;

    private static TaskExecutionResult Success(string attempt = "attempt-2", TaskId? task = null) =>
        TaskExecutionResult.Success(task ?? Task1, Fixtures.Attempt(attempt));

    private static TaskExecutionResult Failed(FailureClass failureClass, string attempt = "attempt-2") =>
        TaskExecutionResult.Classified(Task1, Fixtures.Attempt(attempt), failureClass);

    /// <summary>A Task that has run two Task Execution Attempts, both now ended, and is RUNNING under a third.</summary>
    private static TaskSnapshot TaskWithHistory() =>
        new(Task1, TaskState.Running, null, Fixtures.Executor(), Fixtures.Attempt("attempt-3"), [Fixtures.Ended("attempt-1"), Fixtures.Ended("attempt-2")]);

    private static TaskExecutionResultRejected AssertRejected(TaskExecutionResultDecision decision, string rule)
    {
        var rejected = Assert.IsType<TaskExecutionResultRejected>(decision);
        Assert.False(rejected.IsAccepted);
        Assert.Contains(rejected.Violations, v => v.Rule == rule);
        return rejected;
    }

    // ---- the model ------------------------------------------------------------------------------

    [Fact]
    public void A_result_names_its_task_and_its_one_task_execution_attempt()
    {
        var result = TaskExecutionResult.Success(Task1, Fixtures.Attempt("attempt-2"), [ProducedReference.Create("artifact-1")], ExternalEffectStatus.Create("applied"), Fixtures.Evidence("basis-1"));

        Assert.Equal(Task1, result.TaskId);
        Assert.Equal(Fixtures.Attempt("attempt-2"), result.ExecutionAttemptId);
        Assert.True(result.IsSuccess);
        Assert.Null(result.Classification);
        Assert.Equal(["artifact-1"], result.ProducedReferences.Select(r => r.Value).ToArray());
        Assert.Equal(ExternalEffectStatus.Create("applied"), result.ExternalEffect);
        Assert.Equal(Fixtures.Evidence("basis-1"), result.Basis);
    }

    [Fact]
    public void A_result_uses_the_frozen_outcome_vocabulary_and_invents_no_new_category()
    {
        foreach (var failureClass in FailureClass.All)
        {
            var result = Failed(failureClass);

            Assert.False(result.IsSuccess);
            Assert.Same(failureClass, result.Classification);
            Assert.Equal(failureClass.IsKnownFailure, result.IsKnownFailure);
            Assert.Equal(ReferenceEquals(failureClass, FailureClass.UnknownOutcome), result.IsUnknownOutcome);
        }

        Assert.Throws<ArgumentException>(() => TaskExecutionResult.Classified(Task1, Fixtures.Attempt("a"), Fixtures.Forge<FailureClass>()));
        Assert.Throws<ArgumentNullException>(() => TaskExecutionResult.Classified(Task1, Fixtures.Attempt("a"), null!));
        Assert.Throws<ArgumentNullException>(() => TaskExecutionResult.Success(null!, Fixtures.Attempt("a")));
        Assert.Throws<ArgumentNullException>(() => TaskExecutionResult.Success(Task1, null!));
    }

    [Fact]
    public void The_task_execution_result_is_distinct_from_an_operation_attempts_execution_result()
    {
        Assert.NotEqual(typeof(ExecutionResult), typeof(TaskExecutionResult));
        Assert.Equal(typeof(object), typeof(TaskExecutionResult).BaseType);
        Assert.Equal(typeof(object), typeof(ExecutionResult).BaseType);
        Assert.DoesNotContain(typeof(TaskExecutionResult).GetMethods(BindingFlags.Public | BindingFlags.Static), m => m.Name is "op_Implicit" or "op_Explicit");
        Assert.DoesNotContain(typeof(ExecutionResult).GetMethods(BindingFlags.Public | BindingFlags.Static), m => m.Name is "op_Implicit" or "op_Explicit");

        // An Operation Attempt result names no Task and no Task Execution Attempt; the Task Execution Result must name both.
        Assert.DoesNotContain(typeof(ExecutionResult).GetProperties(), p => p.PropertyType == typeof(TaskId) || p.PropertyType == typeof(ExecutionAttemptId));
        Assert.Contains(typeof(TaskExecutionResult).GetProperties(), p => p.PropertyType == typeof(TaskId));
        Assert.Contains(typeof(TaskExecutionResult).GetProperties(), p => p.PropertyType == typeof(ExecutionAttemptId));

        // Even with identical outcome data they are not equal values.
        object operationAttemptResult = ExecutionResult.Success();
        object taskResult = Success();
        Assert.False(operationAttemptResult.Equals(taskResult));
        Assert.False(taskResult.Equals(operationAttemptResult));
    }

    [Fact]
    public void The_task_execution_result_is_distinct_from_the_attempt_termination_reason()
    {
        Assert.NotEqual(typeof(AttemptTerminationReason), typeof(TaskExecutionResult));
        Assert.DoesNotContain(typeof(TaskExecutionResult).GetProperties(), p => p.PropertyType == typeof(AttemptTerminationReason));
        Assert.DoesNotContain(typeof(AttemptTerminationReason).GetProperties(), p => p.PropertyType == typeof(TaskExecutionResult) || p.PropertyType == typeof(FailureClass));

        // An attempt may end with a termination reason and no result; a result does not say why the attempt stopped.
        var ended = Fixtures.Ended("attempt-2", AttemptTerminationReason.RuntimeInterruption);
        Assert.Same(AttemptTerminationReason.RuntimeInterruption, ended.Termination);
        Assert.DoesNotContain(typeof(EndedExecutionAttempt).GetProperties(), p => p.PropertyType == typeof(TaskExecutionResult));
    }

    [Fact]
    public void A_result_embeds_no_operation_attempt_detail_or_retry_history()
    {
        Type[] operationDetail =
        [
            typeof(ExecutionResult), typeof(OperationId), typeof(OperationAttemptId), typeof(Operation),
            typeof(CompletedOperationAttempt), typeof(ActiveOperationAttempt), typeof(OperationReconciliation),
        ];

        var members = typeof(TaskExecutionResult).GetProperties().Select(p => p.PropertyType).ToList();
        Assert.All(operationDetail, type => Assert.DoesNotContain(type, members));
        Assert.DoesNotContain(
            typeof(TaskExecutionResult).GetProperties().Select(p => p.Name),
            name => new[] { "Retry", "Retries", "Attempts", "History", "Operations" }.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void A_result_has_no_free_text_and_so_no_reasoning_or_chain_of_thought_field()
    {
        Assert.All(typeof(TaskExecutionResult).GetProperties(), property =>
        {
            Assert.NotEqual(typeof(string), property.PropertyType);
            Assert.NotEqual(typeof(object), property.PropertyType);
        });

        string[] reasoningWords = ["Reason", "Thought", "Chain", "Rationale", "Explanation", "Notes", "Message", "Text", "Description", "Prompt"];
        Assert.DoesNotContain(
            typeof(TaskExecutionResult).GetProperties().Select(p => p.Name),
            name => reasoningWords.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(
            typeof(TaskExecutionResult).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).SelectMany(m => m.GetParameters()),
            parameter => parameter.ParameterType == typeof(string));
    }

    [Fact]
    public void A_result_is_immutable_value_equal_deterministic_and_copies_its_references()
    {
        var source = new List<ProducedReference> { ProducedReference.Create("a") };
        var result = TaskExecutionResult.Success(Task1, Fixtures.Attempt("attempt-2"), source);

        source.Add(ProducedReference.Create("b"));
        source.Clear();

        Assert.Equal(["a"], result.ProducedReferences.Select(r => r.Value).ToArray());
        Assert.All(typeof(TaskExecutionResult).GetProperties(), property => Assert.Null(property.SetMethod));
        Assert.Empty(typeof(TaskExecutionResult).GetConstructors());

        Assert.Equal(Success(), Success());
        Assert.Equal(Success().GetHashCode(), Success().GetHashCode());
        Assert.NotEqual(Success(), Success("attempt-1"));
        Assert.NotEqual(Success(), Success(task: TaskId.Create("other")));
        Assert.NotEqual(Success(), Failed(FailureClass.TransientFailure));
        Assert.NotEqual(Success(), TaskExecutionResult.Success(Task1, Fixtures.Attempt("attempt-2"), null, null, Fixtures.Evidence("x")));
        Assert.NotEqual(
            TaskExecutionResult.Success(Task1, Fixtures.Attempt("attempt-2"), [ProducedReference.Create("a")]),
            TaskExecutionResult.Success(Task1, Fixtures.Attempt("attempt-2"), [ProducedReference.Create("b")]));
    }

    // ---- association with an ended attempt --------------------------------------------------------

    [Fact]
    public void A_result_is_associated_with_exactly_the_ended_attempt_it_names()
    {
        var task = TaskWithHistory();
        var before = task with { };
        var result = Success("attempt-2");

        var accepted = Assert.IsType<TaskExecutionResultAccepted>(TaskExecutionResultAssociation.Associate(task, [], result));

        Assert.True(accepted.IsAccepted);
        Assert.Equal(result, accepted.Added);
        Assert.Equal([result], accepted.Recorded.ToArray());
        Assert.Equal(before, task);
    }

    [Fact]
    public void A_result_for_another_task_is_rejected()
    {
        var task = TaskWithHistory();

        AssertRejected(TaskExecutionResultAssociation.Associate(task, [], Success("attempt-2", TaskId.Create("task-other"))), "result.task.mismatch");
    }

    [Fact]
    public void A_result_for_an_attempt_that_is_not_an_ended_attempt_of_the_task_is_rejected()
    {
        var task = TaskWithHistory();

        // The attempt is still running: it has not ended, so nothing can be said of its outcome yet.
        AssertRejected(TaskExecutionResultAssociation.Associate(task, [], Success("attempt-3")), "result.attempt.notEnded");

        // The Task never had this attempt.
        AssertRejected(TaskExecutionResultAssociation.Associate(task, [], Success("attempt-99")), "result.attempt.unknownToTask");
    }

    [Fact]
    public void A_second_result_for_the_same_attempt_is_rejected_whatever_its_content()
    {
        var task = TaskWithHistory();
        var first = Success("attempt-2");

        AssertRejected(TaskExecutionResultAssociation.Associate(task, [first], first), "result.attempt.duplicate");
        foreach (var failureClass in FailureClass.All)
        {
            AssertRejected(TaskExecutionResultAssociation.Associate(task, [first], Failed(failureClass, "attempt-2")), "result.attempt.duplicate");
        }
    }

    [Fact]
    public void Different_attempts_each_take_one_result_and_an_attempt_may_have_none()
    {
        var task = TaskWithHistory();

        var onlyFirst = Assert.IsType<TaskExecutionResultAccepted>(TaskExecutionResultAssociation.Associate(task, [], Success("attempt-1")));
        var both = Assert.IsType<TaskExecutionResultAccepted>(TaskExecutionResultAssociation.Associate(task, onlyFirst.Recorded, Failed(FailureClass.TransientFailure, "attempt-2")));

        Assert.Single(onlyFirst.Recorded);
        Assert.Equal(2, both.Recorded.Length);
        Assert.Equal(["attempt-1", "attempt-2"], both.Recorded.Select(r => r.ExecutionAttemptId.Value).ToArray());

        // Having no result is allowed: nothing demands one for every ended attempt, and the lifecycle never asks for one.
        Assert.Single(onlyFirst.Recorded);
        Assert.DoesNotContain(typeof(TransitionContext).GetProperties(), p => p.PropertyType == typeof(TaskExecutionResult));
    }

    [Fact]
    public void An_already_known_set_of_results_must_itself_be_sound()
    {
        var task = TaskWithHistory();
        var candidate = Success("attempt-1");

        AssertRejected(TaskExecutionResultAssociation.Associate(task, [Success("attempt-2", TaskId.Create("task-other"))], candidate), "result.recorded.otherTask");
        AssertRejected(TaskExecutionResultAssociation.Associate(task, [Success("attempt-2"), Failed(FailureClass.PolicyFailure, "attempt-2")], candidate), "result.recorded.duplicateAttempt");
        AssertRejected(TaskExecutionResultAssociation.Associate(task, [Success("attempt-3")], candidate), "result.recorded.notEndedAttempt");
        AssertRejected(TaskExecutionResultAssociation.Associate(task, [Success("attempt-99")], candidate), "result.recorded.notEndedAttempt");
    }

    [Fact]
    public void An_inconsistent_task_is_rejected_and_null_arguments_are_caller_errors()
    {
        var inconsistent = new TaskSnapshot(Task1, TaskState.Running, null, null, null, null);

        var rejected = Assert.IsType<TaskExecutionResultRejected>(TaskExecutionResultAssociation.Associate(inconsistent, [], Success()));
        Assert.Contains(rejected.Violations, v => v.Rule == "task.inconsistent");
        Assert.Throws<ArgumentNullException>(() => TaskExecutionResultAssociation.Associate(null!, [], Success()));
        Assert.Throws<ArgumentNullException>(() => TaskExecutionResultAssociation.Associate(TaskWithHistory(), null!, Success()));
        Assert.Throws<ArgumentNullException>(() => TaskExecutionResultAssociation.Associate(TaskWithHistory(), [], null!));
    }

    [Fact]
    public void Recording_a_result_never_changes_task_state_whatever_it_reports()
    {
        foreach (var failureClass in FailureClass.All)
        {
            var task = TaskWithHistory();
            var before = task with { };

            var decision = TaskExecutionResultAssociation.Associate(task, [], Failed(failureClass, "attempt-1"));

            Assert.IsType<TaskExecutionResultAccepted>(decision);
            Assert.Equal(before, task);
            Assert.Same(TaskState.Running, task.State);
            Assert.Equal(before.EndedAttempts.ToArray(), task.EndedAttempts.ToArray());
        }

        // The association API takes a snapshot and returns no snapshot or lifecycle decision.
        var methods = typeof(TaskExecutionResultAssociation).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.DoesNotContain(methods, m => m.ReturnType == typeof(TaskSnapshot) || m.ReturnType == typeof(TransitionDecision));
    }

    [Fact]
    public void A_result_of_a_terminal_task_can_still_be_associated_with_its_ended_attempts()
    {
        // Terminal Tasks stay terminal; recording what is known about their last attempt changes nothing about that.
        var running = OpFx.RunningTask("attempt-2");
        var cancelled = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Cancelled, Fixtures.ValidContext(running, TaskState.Cancelled))).Result;

        var decision = TaskExecutionResultAssociation.Associate(cancelled, [], Success("attempt-2"));

        Assert.IsType<TaskExecutionResultAccepted>(decision);
        Assert.Same(TaskState.Cancelled, cancelled.State);
    }

    [Fact]
    public void Association_decisions_are_deterministic_unforgeable_values()
    {
        var task = TaskWithHistory();
        var result = Success("attempt-1");

        Assert.Equal(TaskExecutionResultAssociation.Associate(task, [], result), TaskExecutionResultAssociation.Associate(task, [], result));
        Assert.Equal(
            TaskExecutionResultAssociation.Associate(task, [result], result),
            TaskExecutionResultAssociation.Associate(task, [result], result));

        Assert.Empty(typeof(TaskExecutionResultAccepted).GetConstructors());
        Assert.Empty(typeof(TaskExecutionResultRejected).GetConstructors());
        Assert.All(typeof(TaskExecutionResultAccepted).GetProperties(), p => Assert.Null(p.SetMethod));
        Assert.All(typeof(TaskExecutionResultRejected).GetProperties(), p => Assert.Null(p.SetMethod));
    }

    [Fact]
    public void The_failure_namespace_still_depends_on_neither_the_lifecycle_nor_the_operation_model()
    {
        var referenced = typeof(TaskExecutionResult).Assembly.GetExportedTypes()
            .Where(type => type.Namespace == "Jarvis.Core.Failure")
            .SelectMany(Fixtures.MemberTypes)
            .Select(type => type.Namespace)
            .Distinct()
            .ToList();

        Assert.DoesNotContain("Jarvis.Core.Lifecycle", referenced);
        Assert.DoesNotContain("Jarvis.Core.Operations", referenced);
    }
}