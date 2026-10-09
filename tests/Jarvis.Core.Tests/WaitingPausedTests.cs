using Jarvis.Core.Lifecycle;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

public sealed class WaitingPausedTests
{
    public static TheoryData<string> AllWaitReasons()
    {
        var data = new TheoryData<string>();
        foreach (var reason in WaitReason.Known)
        {
            data.Add(reason.Name);
        }

        return data;
    }

    public static TheoryData<string> OrdinaryWaitReasons()
    {
        var data = new TheoryData<string>();
        foreach (var reason in WaitReason.Known.Where(reason => !reason.IsOutcomeReconciliation))
        {
            data.Add(reason.Name);
        }

        return data;
    }

    [Fact]
    public void There_are_eight_known_wait_reasons_and_only_one_requires_reconciliation()
    {
        Assert.Equal(8, WaitReason.Known.Count);
        Assert.Single(WaitReason.Known, reason => reason.IsOutcomeReconciliation);
    }

    [Theory]
    [MemberData(nameof(AllWaitReasons))]
    public void Entering_waiting_records_the_reason_and_releases_the_executor(string reasonName)
    {
        var reason = Fixtures.ReasonFor(reasonName);
        var running = Fixtures.Snapshot(TaskState.Running);
        var context = Fixtures.ValidContext(running, TaskState.Waiting) with { WaitReason = reason };

        var accepted = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Waiting, context));

        Assert.Same(reason, accepted.Result.WaitReason);
        Assert.Null(accepted.Result.Executor);
        Assert.Null(accepted.Result.ActiveAttempt);
    }

    [Fact]
    public void Entering_waiting_without_a_wait_reason_is_rejected_and_task_stays_running()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var context = Fixtures.ValidContext(running, TaskState.Waiting) with { WaitReason = null };

        Fixtures.AssertRejected(
            Fixtures.Decide(running, TaskState.Waiting, context),
            ViolationCategory.MissingOrMalformedContext,
            "context.waitReason.missing");
        Assert.Same(TaskState.Running, running.State);
        Assert.NotNull(running.Executor);
    }

    [Theory]
    [MemberData(nameof(AllWaitReasons))]
    public void Leaving_waiting_clears_the_wait_reason(string reasonName)
    {
        var reason = Fixtures.ReasonFor(reasonName);
        var waiting = Fixtures.Snapshot(TaskState.Waiting, reason);

        foreach (var target in new[] { TaskState.Paused, TaskState.Cancelled })
        {
            var accepted = Fixtures.AssertAccepted(
                Fixtures.Decide(waiting, target, Fixtures.ValidContext(waiting, target)));
            Assert.Null(accepted.Result.WaitReason);
        }
    }

    [Theory]
    [MemberData(nameof(OrdinaryWaitReasons))]
    public void Ordinary_waiting_reasons_leave_without_any_reconciliation_evidence(string reasonName)
    {
        var waiting = Fixtures.Snapshot(TaskState.Waiting, Fixtures.ReasonFor(reasonName));

        foreach (var target in new[] { TaskState.Ready, TaskState.Succeeded, TaskState.Failed })
        {
            var context = Fixtures.ValidContext(waiting, target);
            Assert.Null(context.ReconciliationDisposition);
            Fixtures.AssertAccepted(Fixtures.Decide(waiting, target, context));
        }
    }

    [Theory]
    [MemberData(nameof(OrdinaryWaitReasons))]
    public void Ordinary_waiting_to_ready_still_needs_that_reasons_condition_cleared_evidence(string reasonName)
    {
        var waiting = Fixtures.Snapshot(TaskState.Waiting, Fixtures.ReasonFor(reasonName));
        var context = Fixtures.ValidContext(waiting, TaskState.Ready) with { ConditionClearedEvidence = null };

        Fixtures.AssertRejected(
            Fixtures.Decide(waiting, TaskState.Ready, context),
            ViolationCategory.MissingOrMalformedContext,
            "context.conditionCleared.missing");
    }

    [Theory]
    [MemberData(nameof(OrdinaryWaitReasons))]
    public void A_stray_disposition_does_not_affect_an_ordinary_wait(string reasonName)
    {
        var waiting = Fixtures.Snapshot(TaskState.Waiting, Fixtures.ReasonFor(reasonName));
        var stray = new ReconciliationDispositionEvidence(ReconciliationDisposition.Unresolved, Fixtures.Evidence("stray"));
        var context = Fixtures.ValidContext(waiting, TaskState.Ready) with { ReconciliationDisposition = stray };

        Fixtures.AssertAccepted(Fixtures.Decide(waiting, TaskState.Ready, context));
    }

    [Fact]
    public void Waiting_and_paused_are_different_states_with_different_requirements()
    {
        Assert.NotSame(TaskState.Waiting, TaskState.Paused);

        // WAITING to READY: a condition cleared; no control authorization needed.
        var waiting = Fixtures.Snapshot(TaskState.Waiting);
        var clearedOnly = new TransitionContext
        {
            Timestamp = new Timestamp(1),
            ConditionClearedEvidence = Fixtures.Evidence("cleared"),
        };
        Fixtures.AssertAccepted(Fixtures.Decide(waiting, TaskState.Ready, clearedOnly));

        // WAITING to PAUSED: a deliberate suspension; needs PAUSE control authorization.
        Fixtures.AssertRejected(
            Fixtures.Decide(waiting, TaskState.Paused, new TransitionContext { Timestamp = new Timestamp(1) }),
            ViolationCategory.MissingControlEvidence,
            "control.pause.authorization.missing");

        // PAUSED to READY: a deliberate resume; needs RESUME control authorization, no condition evidence.
        var paused = Fixtures.Snapshot(TaskState.Paused);
        Fixtures.AssertRejected(
            Fixtures.Decide(paused, TaskState.Ready, clearedOnly),
            ViolationCategory.MissingControlEvidence,
            "control.resume.authorization.missing");
    }

    [Fact]
    public void Waiting_and_paused_hold_no_executor_and_paused_has_no_wait_reason()
    {
        var running = Fixtures.Snapshot(TaskState.Running);

        var waiting = Fixtures.AssertAccepted(
            Fixtures.Decide(running, TaskState.Waiting, Fixtures.ValidContext(running, TaskState.Waiting))).Result;
        var paused = Fixtures.AssertAccepted(
            Fixtures.Decide(running, TaskState.Paused, Fixtures.ValidContext(running, TaskState.Paused))).Result;

        Assert.Null(waiting.Executor);
        Assert.Null(paused.Executor);
        Assert.NotNull(waiting.WaitReason);
        Assert.Null(paused.WaitReason);
    }

    [Fact]
    public void A_waiting_task_must_have_a_wait_reason_and_no_other_task_may_have_one()
    {
        var waitingWithoutReason = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Waiting, null, null, null, null);
        var forgedReason = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Waiting, Fixtures.Forge<WaitReason>(), null, null, null);

        Assert.Contains(waitingWithoutReason.Validate(), v => v.Rule == "waiting.reason.missing");
        Assert.Contains(forgedReason.Validate(), v => v.Rule == "waiting.reason.undefined");

        foreach (var state in TaskState.All.Where(state => !ReferenceEquals(state, TaskState.Waiting) && !ReferenceEquals(state, TaskState.Running)))
        {
            var withReason = new TaskSnapshot(Fixtures.TaskIdentity, state, WaitReason.Dependency, null, null, null);
            Assert.Contains(withReason.Validate(), v => v.Rule == "waitReason.outsideWaiting");
            Fixtures.AssertRejected(
                Fixtures.Decide(withReason, TaskState.Cancelled, Fixtures.RichContext()),
                ViolationCategory.InconsistentInputState);
        }

        Fixtures.AssertRejected(
            Fixtures.Decide(waitingWithoutReason, TaskState.Ready, Fixtures.RichContext()),
            ViolationCategory.InconsistentInputState);
    }

    [Fact]
    public void There_is_no_pausing_or_reconciling_state()
    {
        string[] names = [.. TaskState.All.Select(state => state.Name)];
        Assert.DoesNotContain("PAUSING", names);
        Assert.DoesNotContain("RECONCILING", names);
        Assert.Equal(8, names.Length);
    }
}