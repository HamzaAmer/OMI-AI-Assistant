using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

public sealed class ExecutorInvariantTests
{
    private static readonly string[] ExitsFromRunning = ["READY", "WAITING", "PAUSED", "SUCCEEDED", "FAILED", "CANCELLED"];

    public static TheoryData<string> RunningExits()
    {
        var data = new TheoryData<string>();
        foreach (var exit in ExitsFromRunning)
        {
            data.Add(exit);
        }

        return data;
    }

    [Fact]
    public void Entering_running_establishes_one_executor_and_one_attempt_from_explicit_context()
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        var context = Fixtures.ValidContext(ready, TaskState.Running);

        var accepted = Fixtures.AssertAccepted(Fixtures.Decide(ready, TaskState.Running, context));

        Assert.Same(TaskState.Running, accepted.Result.State);
        Assert.Equal(context.Executor, accepted.Result.Executor);
        Assert.Equal(context.NewExecutionAttemptId, accepted.Result.ActiveAttempt);
        Assert.Null(accepted.Result.WaitReason);
        Assert.Equal(ready.EndedAttempts.ToArray(), accepted.Result.EndedAttempts.ToArray());
    }

    [Fact]
    public void Entering_running_without_an_executor_or_attempt_identity_is_rejected()
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        var valid = Fixtures.ValidContext(ready, TaskState.Running);

        Fixtures.AssertRejected(
            Fixtures.Decide(ready, TaskState.Running, valid with { Executor = null }),
            ViolationCategory.ExecutorAttemptRuleViolation,
            "enter.executor.missing");

        Fixtures.AssertRejected(
            Fixtures.Decide(ready, TaskState.Running, valid with { NewExecutionAttemptId = null }),
            ViolationCategory.ExecutorAttemptRuleViolation,
            "enter.attempt.missing");

        var both = Fixtures.AssertRejected(
            Fixtures.Decide(ready, TaskState.Running, valid with { Executor = null, NewExecutionAttemptId = null }),
            ViolationCategory.ExecutorAttemptRuleViolation);
        Assert.Equal(2, both.Violations.Count(v => v.Category == ViolationCategory.ExecutorAttemptRuleViolation));
    }

    [Fact]
    public void A_reused_execution_attempt_identity_is_rejected()
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        var reused = Fixtures.ValidContext(ready, TaskState.Running) with { NewExecutionAttemptId = Fixtures.Attempt("attempt-1") };

        Fixtures.AssertRejected(
            Fixtures.Decide(ready, TaskState.Running, reused),
            ViolationCategory.ExecutorAttemptRuleViolation,
            "enter.attempt.duplicate");
    }

    [Theory]
    [MemberData(nameof(RunningExits))]
    public void Leaving_running_releases_the_executor_and_ends_the_attempt(string targetName)
    {
        var target = Fixtures.State(targetName);
        var running = Fixtures.Snapshot(TaskState.Running);
        var activeBefore = running.ActiveAttempt!;

        var accepted = Fixtures.AssertAccepted(
            Fixtures.Decide(running, target, Fixtures.ValidContext(running, target)));

        Assert.Null(accepted.Result.Executor);
        Assert.Null(accepted.Result.ActiveAttempt);
        var expectedIds = running.EndedAttempts.Select(ended => ended.Id).Append(activeBefore).ToArray();
        Assert.Equal(expectedIds, accepted.Result.EndedAttempts.Select(ended => ended.Id).ToArray());

        // The ended attempt keeps the reason it ended.
        var context = Fixtures.ValidContext(running, target);
        Assert.Same(context.AttemptTermination, accepted.Result.EndedAttempts[^1].Termination);
    }

    [Fact]
    public void Only_running_results_hold_an_executor_or_active_attempt()
    {
        foreach (var transition in TaskLifecycle.CanonicalTransitions)
        {
            var snapshot = Fixtures.Snapshot(transition.From);
            var accepted = Fixtures.AssertAccepted(
                Fixtures.Decide(snapshot, transition.To, Fixtures.ValidContext(snapshot, transition.To)));

            var isRunning = ReferenceEquals(accepted.Result.State, TaskState.Running);
            Assert.Equal(isRunning, accepted.Result.Executor is not null);
            Assert.Equal(isRunning, accepted.Result.ActiveAttempt is not null);
        }
    }

    [Fact]
    public void A_task_can_run_again_only_with_a_fresh_attempt_identity()
    {
        var created = TaskSnapshot.NewTask(Fixtures.TaskIdentity);
        var ready = Fixtures.AssertAccepted(Fixtures.Decide(created, TaskState.Ready, Fixtures.ValidContext(created, TaskState.Ready))).Result;

        var first = ready;
        var firstRun = Fixtures.AssertAccepted(Fixtures.Decide(first, TaskState.Running,
            Fixtures.ValidContext(first, TaskState.Running) with { NewExecutionAttemptId = Fixtures.Attempt("run-1") })).Result;
        var backToReady = Fixtures.AssertAccepted(Fixtures.Decide(firstRun, TaskState.Ready,
            Fixtures.ValidContext(firstRun, TaskState.Ready))).Result;
        Assert.Equal(new[] { Fixtures.Attempt("run-1") }, backToReady.EndedAttempts.Select(ended => ended.Id).ToArray());

        // Reusing run-1 is rejected; run-2 is accepted.
        Fixtures.AssertRejected(
            Fixtures.Decide(backToReady, TaskState.Running,
                Fixtures.ValidContext(backToReady, TaskState.Running) with { NewExecutionAttemptId = Fixtures.Attempt("run-1") }),
            ViolationCategory.ExecutorAttemptRuleViolation,
            "enter.attempt.duplicate");

        var secondRun = Fixtures.AssertAccepted(Fixtures.Decide(backToReady, TaskState.Running,
            Fixtures.ValidContext(backToReady, TaskState.Running) with { NewExecutionAttemptId = Fixtures.Attempt("run-2") })).Result;
        Assert.Equal(Fixtures.Attempt("run-2"), secondRun.ActiveAttempt);
        Assert.Equal(new[] { Fixtures.Attempt("run-1") }, secondRun.EndedAttempts.Select(ended => ended.Id).ToArray());
    }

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
    public void A_non_running_task_cannot_retain_an_executor_or_active_attempt(string stateName)
    {
        var state = Fixtures.State(stateName);
        var reason = ReferenceEquals(state, TaskState.Waiting) ? WaitReason.Dependency : null;

        var withExecutor = new TaskSnapshot(Fixtures.TaskIdentity, state, reason, Fixtures.Executor(), null, null);
        var withAttempt = new TaskSnapshot(Fixtures.TaskIdentity, state, reason, null, Fixtures.Attempt("a-1"), null);

        foreach (var snapshot in new[] { withExecutor, withAttempt })
        {
            Assert.NotEmpty(snapshot.Validate());
            foreach (var target in TaskState.All)
            {
                Fixtures.AssertRejected(
                    Fixtures.Decide(snapshot, target, Fixtures.RichContext()),
                    ViolationCategory.InconsistentInputState);
            }
        }

        Assert.Contains(withExecutor.Validate(), v => v.Rule == "executor.outsideRunning");
        Assert.Contains(withAttempt.Validate(), v => v.Rule == "attempt.outsideRunning");
    }

    [Fact]
    public void A_running_task_must_have_exactly_one_executor_and_one_attempt()
    {
        var noExecutor = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Running, null, null, Fixtures.Attempt("a-1"), null);
        var noAttempt = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Running, null, Fixtures.Executor(), null, null);
        var neither = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Running, null, null, null, null);

        Assert.Contains(noExecutor.Validate(), v => v.Rule == "running.executor.missing");
        Assert.Contains(noAttempt.Validate(), v => v.Rule == "running.attempt.missing");
        Assert.Equal(2, neither.Validate().Count);

        foreach (var snapshot in new[] { noExecutor, noAttempt, neither })
        {
            Fixtures.AssertRejected(
                Fixtures.Decide(snapshot, TaskState.Ready, Fixtures.ValidContext(Fixtures.Snapshot(TaskState.Running), TaskState.Ready)),
                ViolationCategory.InconsistentInputState);
        }
    }

    [Fact]
    public void An_attempt_identity_cannot_be_both_active_and_ended_or_ended_twice()
    {
        var activeAlsoEnded = new TaskSnapshot(
            Fixtures.TaskIdentity, TaskState.Running, null, Fixtures.Executor(), Fixtures.Attempt("a-1"), [Fixtures.Ended("a-1")]);
        var endedTwice = new TaskSnapshot(
            Fixtures.TaskIdentity, TaskState.Ready, null, null, null, [Fixtures.Ended("a-1"), Fixtures.Ended("a-1")]);

        Assert.Contains(activeAlsoEnded.Validate(), v => v.Rule == "attempt.active.alreadyEnded");
        Assert.Contains(endedTwice.Validate(), v => v.Rule == "attempts.ended.duplicate");
        Fixtures.AssertRejected(Fixtures.Decide(endedTwice, TaskState.Running, Fixtures.RichContext()), ViolationCategory.InconsistentInputState);
    }
}