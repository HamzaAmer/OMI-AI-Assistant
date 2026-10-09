using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

/// <summary>For each canonical transition the oracle context is minimal: it is accepted, and removing any member of it is rejected.</summary>
public sealed class TransitionContextTests
{
    public static TheoryData<string, string, string> CanonicalVariants()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var transition in TaskLifecycle.CanonicalTransitions)
        {
            data.Add(transition.From.Name, transition.To.Name, "default");
        }

        foreach (var to in new[] { "READY", "SUCCEEDED", "FAILED" })
        {
            data.Add("WAITING", to, "outcomeReconciliation");
        }

        data.Add("RUNNING", "READY", "handoff");
        data.Add("RUNNING", "READY", "runtimeInterruption");
        return data;
    }

    private static TaskSnapshot SnapshotFor(TaskState from, string variant) =>
        variant == "outcomeReconciliation"
            ? Fixtures.Snapshot(from, WaitReason.OutcomeReconciliation)
            : Fixtures.Snapshot(from);

    [Theory]
    [MemberData(nameof(CanonicalVariants))]
    public void The_minimal_context_is_accepted(string fromName, string toName, string variant)
    {
        var from = Fixtures.State(fromName);
        var to = Fixtures.State(toName);
        var snapshot = SnapshotFor(from, variant);

        var accepted = Fixtures.AssertAccepted(
            Fixtures.Decide(snapshot, to, Fixtures.ValidContext(snapshot, to, variant)));
        Assert.Same(to, accepted.Result.State);
    }

    [Theory]
    [MemberData(nameof(CanonicalVariants))]
    public void Removing_any_member_of_the_minimal_context_is_rejected(string fromName, string toName, string variant)
    {
        var from = Fixtures.State(fromName);
        var to = Fixtures.State(toName);
        var snapshot = SnapshotFor(from, variant);
        var valid = Fixtures.ValidContext(snapshot, to, variant);

        var removable = Fixtures.ContextFields.Where(field => field.Has(valid)).ToList();
        Assert.Contains(removable, field => field.Name == "Timestamp");

        foreach (var field in removable)
        {
            var reduced = field.Remove(valid);
            Assert.False(field.Has(reduced));

            var rejected = Assert.IsType<TransitionRejected>(Fixtures.Decide(snapshot, to, reduced));
            Assert.All(rejected.Violations, violation =>
                Assert.DoesNotContain(
                    violation.Category,
                    new[]
                    {
                        ViolationCategory.NonCanonicalTransition,
                        ViolationCategory.TerminalSource,
                        ViolationCategory.InconsistentInputState,
                    }));
        }
    }

    [Fact]
    public void An_absent_context_is_treated_as_an_empty_context_for_every_canonical_transition()
    {
        foreach (var transition in TaskLifecycle.CanonicalTransitions)
        {
            var snapshot = Fixtures.Snapshot(transition.From);
            Assert.Equal(
                Fixtures.Decide(snapshot, transition.To, TransitionContext.Empty),
                Fixtures.Decide(snapshot, transition.To, null));
            Assert.IsType<TransitionRejected>(Fixtures.Decide(snapshot, transition.To, null));
        }
    }

    [Fact]
    public void A_wrong_attempt_termination_reason_is_malformed_context()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var cases = new (TaskState To, AttemptTerminationReason Wrong)[]
        {
            (TaskState.Ready, AttemptTerminationReason.Completed),
            (TaskState.Ready, AttemptTerminationReason.Waiting),
            (TaskState.Waiting, AttemptTerminationReason.Completed),
            (TaskState.Succeeded, AttemptTerminationReason.Cancelled),
            (TaskState.Cancelled, AttemptTerminationReason.Completed),
        };

        foreach (var (to, wrong) in cases)
        {
            var context = Fixtures.ValidContext(running, to) with { AttemptTermination = wrong };
            Fixtures.AssertRejected(
                Fixtures.Decide(running, to, context),
                ViolationCategory.MissingOrMalformedContext,
                "context.attemptTermination.mismatch");
        }
    }

    [Fact]
    public void A_forged_termination_reason_or_wait_reason_is_malformed_context()
    {
        var running = Fixtures.Snapshot(TaskState.Running);

        var forgedTermination = Fixtures.ValidContext(running, TaskState.Ready)
            with { AttemptTermination = Fixtures.Forge<AttemptTerminationReason>() };
        Fixtures.AssertRejected(
            Fixtures.Decide(running, TaskState.Ready, forgedTermination),
            ViolationCategory.MissingOrMalformedContext,
            "context.attemptTermination.mismatch");

        var forgedWaitReason = Fixtures.ValidContext(running, TaskState.Waiting)
            with { WaitReason = Fixtures.Forge<WaitReason>() };
        Fixtures.AssertRejected(
            Fixtures.Decide(running, TaskState.Waiting, forgedWaitReason),
            ViolationCategory.MissingOrMalformedContext,
            "context.waitReason.missing");
    }

    [Fact]
    public void Handoff_requires_the_recorded_handoff()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var withoutRecord = Fixtures.ValidContext(running, TaskState.Ready, "handoff") with { HandoffRecord = null };
        Fixtures.AssertRejected(
            Fixtures.Decide(running, TaskState.Ready, withoutRecord),
            ViolationCategory.MissingOrMalformedContext,
            "context.handoffRecord.missing");
    }

    [Fact]
    public void Extra_context_that_a_transition_does_not_need_is_tolerated()
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        // RichContext minus the attempt termination, which is not extra but inapplicable outside RUNNING.
        var rich = Fixtures.RichContext() with { AttemptTermination = null };
        Fixtures.AssertAccepted(Fixtures.Decide(ready, TaskState.Running, rich));

        var created = Fixtures.Snapshot(TaskState.Created);
        Fixtures.AssertAccepted(Fixtures.Decide(created, TaskState.Ready, rich));
    }
}