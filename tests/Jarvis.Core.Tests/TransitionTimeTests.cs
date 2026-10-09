using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

/// <summary>The supplied timestamp is preserved on the accepted decision, never stored in the Task snapshot.</summary>
public sealed class TransitionTimeTests
{
    [Fact]
    public void Every_accepted_canonical_transition_preserves_the_supplied_time()
    {
        var index = 0;
        foreach (var transition in TaskLifecycle.CanonicalTransitions)
        {
            var snapshot = Fixtures.Snapshot(transition.From);
            var supplied = new Timestamp(1000 + index++);
            var context = Fixtures.ValidContext(snapshot, transition.To) with { Timestamp = supplied };

            var accepted = Fixtures.AssertAccepted(Fixtures.Decide(snapshot, transition.To, context));

            Assert.Equal(supplied, accepted.OccurredAt);
        }

        Assert.Equal(21, index);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    [InlineData(long.MaxValue)]
    public void The_timestamp_is_opaque_and_preserved_exactly(long value)
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        var context = Fixtures.ValidContext(ready, TaskState.Running) with { Timestamp = new Timestamp(value) };

        Assert.Equal(value, Fixtures.AssertAccepted(Fixtures.Decide(ready, TaskState.Running, context)).OccurredAt.Value);
    }

    [Fact]
    public void The_same_transition_at_different_times_differs_only_in_the_decision_time()
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        var baseContext = Fixtures.ValidContext(ready, TaskState.Running);

        var early = Fixtures.AssertAccepted(Fixtures.Decide(ready, TaskState.Running, baseContext with { Timestamp = new Timestamp(1) }));
        var late = Fixtures.AssertAccepted(Fixtures.Decide(ready, TaskState.Running, baseContext with { Timestamp = new Timestamp(2) }));

        Assert.NotEqual(early.OccurredAt, late.OccurredAt);
        Assert.Equal(early.Result, late.Result);
        Assert.NotEqual(early, late);
    }

    [Fact]
    public void The_snapshot_holds_no_time_or_history_of_transitions()
    {
        var names = typeof(TaskSnapshot).GetProperties().Select(property => property.Name).ToArray();

        string[] timeOrHistoryWords = ["Time", "Stamp", "Occurred", "History", "Log"];
        Assert.DoesNotContain(names, name => timeOrHistoryWords.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)));

        var ready = Fixtures.Snapshot(TaskState.Ready);
        var result = Fixtures.AssertAccepted(
            Fixtures.Decide(ready, TaskState.Running, Fixtures.ValidContext(ready, TaskState.Running))).Result;
        Assert.Equal(ready.EndedAttempts.Length, result.EndedAttempts.Length);
    }

    [Fact]
    public void A_missing_timestamp_rejects_every_canonical_transition()
    {
        foreach (var transition in TaskLifecycle.CanonicalTransitions)
        {
            var snapshot = Fixtures.Snapshot(transition.From);
            var context = Fixtures.ValidContext(snapshot, transition.To) with { Timestamp = null };

            var rejected = Assert.IsType<TransitionRejected>(Fixtures.Decide(snapshot, transition.To, context));
            Assert.Contains(rejected.Violations, v => v.Rule == "context.timestamp.missing");
        }
    }
}