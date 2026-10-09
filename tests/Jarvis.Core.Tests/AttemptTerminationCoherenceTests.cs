using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

/// <summary>An attempt termination reason is accepted only for a transition it can semantically describe.</summary>
public sealed class AttemptTerminationCoherenceTests
{
    // Written independently of the engine: which reasons describe each exit from RUNNING.
    private static readonly Dictionary<string, string[]> Coherent = new()
    {
        ["READY"] = ["HANDOFF", "RUNTIME_INTERRUPTION", "ATTEMPT_FAILURE"],
        ["WAITING"] = ["WAITING"],
        ["PAUSED"] = ["PAUSED"],
        ["SUCCEEDED"] = ["COMPLETED"],
        ["FAILED"] = ["ATTEMPT_FAILURE", "RUNTIME_INTERRUPTION"],
        ["CANCELLED"] = ["CANCELLED"],
    };

    public static TheoryData<string, string> EveryExitAndReason()
    {
        var data = new TheoryData<string, string>();
        foreach (var target in Coherent.Keys)
        {
            foreach (var reason in AttemptTerminationReason.All)
            {
                data.Add(target, reason.Name);
            }
        }

        return data;
    }

    [Fact]
    public void The_matrix_covers_six_exits_and_seven_reasons()
    {
        Assert.Equal(6, Coherent.Count);
        Assert.Equal(42, EveryExitAndReason().Count);
    }

    [Theory]
    [MemberData(nameof(EveryExitAndReason))]
    public void A_reason_is_accepted_only_where_it_is_semantically_coherent(string targetName, string reasonName)
    {
        var target = Fixtures.State(targetName);
        var reason = AttemptTerminationReason.All.Single(r => r.Name == reasonName);
        var running = Fixtures.Snapshot(TaskState.Running);

        // A handoff record is supplied whenever the reason is HANDOFF, so the record can never be the reason for rejection:
        // it must not make an incoherent HANDOFF acceptable either.
        var context = Fixtures.ValidContext(running, target) with
        {
            AttemptTermination = reason,
            HandoffRecord = reasonName == "HANDOFF" ? Fixtures.Evidence("handoff-record") : null,
        };

        var decision = Fixtures.Decide(running, target, context);

        if (Coherent[targetName].Contains(reasonName))
        {
            Fixtures.AssertAccepted(decision);
        }
        else if (targetName == "PAUSED")
        {
            Fixtures.AssertRejected(decision, ViolationCategory.MissingControlEvidence, "pause.attemptTermination.mismatch");
        }
        else
        {
            Fixtures.AssertRejected(decision, ViolationCategory.MissingOrMalformedContext, "context.attemptTermination.mismatch");
        }
    }

    [Fact]
    public void Handoff_is_valid_only_for_running_to_ready()
    {
        var accepting = Coherent.Where(pair => pair.Value.Contains("HANDOFF")).Select(pair => pair.Key).ToArray();
        Assert.Equal(["READY"], accepting);

        var running = Fixtures.Snapshot(TaskState.Running);
        foreach (var target in new[] { TaskState.Waiting, TaskState.Paused, TaskState.Succeeded, TaskState.Failed, TaskState.Cancelled })
        {
            var context = Fixtures.ValidContext(running, target) with
            {
                AttemptTermination = AttemptTerminationReason.Handoff,
                HandoffRecord = Fixtures.Evidence("handoff-record"),
            };
            Assert.IsType<TransitionRejected>(Fixtures.Decide(running, target, context));
        }
    }

    [Fact]
    public void Handoff_to_ready_requires_the_recorded_handoff_evidence()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var valid = Fixtures.ValidContext(running, TaskState.Ready, "handoff");
        Assert.NotNull(valid.HandoffRecord);
        Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Ready, valid));

        Fixtures.AssertRejected(
            Fixtures.Decide(running, TaskState.Ready, valid with { HandoffRecord = null }),
            ViolationCategory.MissingOrMalformedContext,
            "context.handoffRecord.missing");
    }

    [Fact]
    public void Other_reasons_to_ready_do_not_require_a_handoff_record()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        foreach (var reason in new[] { AttemptTerminationReason.RuntimeInterruption, AttemptTerminationReason.AttemptFailure })
        {
            var context = Fixtures.ValidContext(running, TaskState.Ready) with { AttemptTermination = reason, HandoffRecord = null };
            Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Ready, context));
        }
    }

    [Fact]
    public void A_termination_reason_is_meaningless_outside_running_and_is_rejected()
    {
        foreach (var transition in TaskLifecycle.CanonicalTransitions.Where(t => !ReferenceEquals(t.From, TaskState.Running)))
        {
            var snapshot = Fixtures.Snapshot(transition.From);
            foreach (var reason in AttemptTerminationReason.All)
            {
                var context = Fixtures.ValidContext(snapshot, transition.To) with { AttemptTermination = reason };
                Fixtures.AssertRejected(
                    Fixtures.Decide(snapshot, transition.To, context),
                    ViolationCategory.MissingOrMalformedContext,
                    "context.attemptTermination.notApplicable");
            }
        }
    }

    [Fact]
    public void Failed_accepts_only_failure_or_interruption()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var accepted = AttemptTerminationReason.All.Where(reason =>
            Fixtures.Decide(running, TaskState.Failed, Fixtures.ValidContext(running, TaskState.Failed) with { AttemptTermination = reason }) is TransitionAccepted)
            .Select(reason => reason.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(["ATTEMPT_FAILURE", "RUNTIME_INTERRUPTION"], accepted);
    }

    [Fact]
    public void An_unknown_termination_reason_is_rejected()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        foreach (var target in new[] { TaskState.Ready, TaskState.Waiting, TaskState.Succeeded, TaskState.Failed, TaskState.Cancelled })
        {
            var context = Fixtures.ValidContext(running, target) with { AttemptTermination = Fixtures.Forge<AttemptTerminationReason>() };
            Assert.IsType<TransitionRejected>(Fixtures.Decide(running, target, context));
        }
    }
}