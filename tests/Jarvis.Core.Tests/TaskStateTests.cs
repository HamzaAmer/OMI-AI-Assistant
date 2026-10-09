using Jarvis.Core.Lifecycle;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

public sealed class TaskStateTests
{
    private static readonly string[] FrozenStates =
        ["CREATED", "READY", "RUNNING", "WAITING", "PAUSED", "SUCCEEDED", "FAILED", "CANCELLED"];

    [Fact]
    public void There_are_exactly_the_eight_frozen_states()
    {
        Assert.Equal(FrozenStates, TaskState.All.Select(state => state.Name));
        Assert.Equal(8, TaskState.All.Distinct().Count());
    }

    [Fact]
    public void Exactly_succeeded_failed_and_cancelled_are_terminal()
    {
        Assert.Equal(
            ["SUCCEEDED", "FAILED", "CANCELLED"],
            TaskState.All.Where(state => state.IsTerminal).Select(state => state.Name));
    }

    [Theory]
    [InlineData("PAUSING")]
    [InlineData("PLANNING")]
    [InlineData("REJECTED")]
    [InlineData("RECONCILING")]
    [InlineData("running")]
    [InlineData("")]
    [InlineData(null)]
    public void Undefined_state_names_cannot_be_parsed(string? name)
    {
        Assert.False(TaskState.TryParse(name, out var state));
        Assert.Null(state);
    }

    [Fact]
    public void Frozen_state_names_parse_to_the_canonical_instances()
    {
        foreach (var name in FrozenStates)
        {
            Assert.True(TaskState.TryParse(name, out var state));
            Assert.Contains(state, TaskState.All);
            Assert.True(TaskState.IsCanonical(state));
        }
    }

    [Fact]
    public void No_state_can_be_constructed_outside_the_closed_set()
    {
        Assert.Empty(typeof(TaskState).GetConstructors());
        Assert.False(TaskState.IsCanonical(null));
    }

    [Fact]
    public void A_forged_state_is_not_canonical()
    {
        var forged = Fixtures.Forge<TaskState>();
        Assert.False(TaskState.IsCanonical(forged));
        Assert.DoesNotContain(forged, TaskState.All);
    }

    [Fact]
    public void An_undefined_current_state_is_rejected_as_inconsistent_input_and_never_mutates()
    {
        var forged = Fixtures.Forge<TaskState>();
        var snapshot = new Jarvis.Core.Lifecycle.TaskSnapshot(Fixtures.TaskIdentity, forged, null, null, null, null);

        foreach (var target in TaskState.All)
        {
            var decision = Fixtures.Decide(snapshot, target, Fixtures.RichContext());
            Fixtures.AssertRejected(decision, ViolationCategory.InconsistentInputState, "state.undefined");
        }
    }

    [Fact]
    public void An_undefined_target_state_is_rejected_for_every_source_state()
    {
        var forged = Fixtures.Forge<TaskState>();

        foreach (var source in TaskState.All)
        {
            var snapshot = Fixtures.Snapshot(source);
            var decision = Fixtures.Decide(snapshot, forged, Fixtures.RichContext());
            Fixtures.AssertRejected(decision, ViolationCategory.NonCanonicalTransition, "target.undefined");
        }
    }

    [Fact]
    public void Value_sets_report_forged_values_as_undefined()
    {
        Assert.False(WaitReason.IsValid(Fixtures.Forge<WaitReason>()));
        Assert.False(AttemptTerminationReason.IsCanonical(Fixtures.Forge<AttemptTerminationReason>()));
        Assert.False(ReconciliationDisposition.IsCanonical(Fixtures.Forge<ReconciliationDisposition>()));
        Assert.Equal(8, WaitReason.Known.Count);
        Assert.Equal(7, AttemptTerminationReason.All.Count);
        Assert.Equal(4, ReconciliationDisposition.All.Count);
    }
}