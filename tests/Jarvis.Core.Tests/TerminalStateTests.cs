using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

public sealed class TerminalStateTests
{
    public static TheoryData<string> TerminalStates()
    {
        var data = new TheoryData<string>();
        foreach (var state in TaskState.All.Where(state => state.IsTerminal))
        {
            data.Add(state.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(TerminalStates))]
    public void A_terminal_task_never_resurrects_whatever_the_target_or_context(string terminalName)
    {
        var terminal = Fixtures.State(terminalName);
        var snapshot = Fixtures.Snapshot(terminal);

        foreach (var target in TaskState.All)
        {
            TransitionContext?[] contexts =
            [
                null,
                TransitionContext.Empty,
                Fixtures.RichContext(),
                Fixtures.ValidContext(Fixtures.Snapshot(TaskState.Ready), target),
                Fixtures.ValidContext(Fixtures.Snapshot(TaskState.Running), target),
            ];

            foreach (var context in contexts)
            {
                var rejected = Fixtures.AssertRejected(
                    Fixtures.Decide(snapshot, target, context),
                    ViolationCategory.TerminalSource,
                    "source.terminal");
                Assert.Single(rejected.Violations);
            }
        }

        // The Task is still the same terminal Task.
        Assert.Same(terminal, snapshot.State);
    }

    [Fact]
    public void No_canonical_transition_leaves_a_terminal_state()
    {
        Assert.DoesNotContain(TaskLifecycle.CanonicalTransitions, t => t.From.IsTerminal);
        Assert.Equal(21, TaskLifecycle.CanonicalTransitions.Count(t => !t.From.IsTerminal));
    }

    [Fact]
    public void Every_non_terminal_state_can_reach_cancelled_and_failed()
    {
        foreach (var state in TaskState.All.Where(state => !state.IsTerminal))
        {
            Assert.True(TaskLifecycle.IsCanonical(state, TaskState.Cancelled), $"{state} to CANCELLED");
            Assert.True(TaskLifecycle.IsCanonical(state, TaskState.Failed), $"{state} to FAILED");
        }
    }

    [Fact]
    public void Succeeded_is_reachable_only_from_running_and_waiting()
    {
        var sources = TaskLifecycle.CanonicalTransitions
            .Where(t => ReferenceEquals(t.To, TaskState.Succeeded))
            .Select(t => t.From.Name)
            .OrderBy(name => name, StringComparer.Ordinal);
        Assert.Equal(["RUNNING", "WAITING"], sources);
    }
}