using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

/// <summary>The complete 8 x 8 = 64 state-pair matrix, derived from the frozen CORE-TASK-LIFECYCLE table.</summary>
public sealed class LifecycleMatrixTests
{
    // Written out independently of the engine, straight from the frozen 21-transition table.
    private static readonly HashSet<(string From, string To)> FrozenTransitions =
    [
        ("CREATED", "READY"), ("CREATED", "CANCELLED"), ("CREATED", "FAILED"),
        ("READY", "RUNNING"), ("READY", "PAUSED"), ("READY", "CANCELLED"), ("READY", "FAILED"),
        ("RUNNING", "READY"), ("RUNNING", "WAITING"), ("RUNNING", "PAUSED"),
        ("RUNNING", "SUCCEEDED"), ("RUNNING", "FAILED"), ("RUNNING", "CANCELLED"),
        ("WAITING", "READY"), ("WAITING", "PAUSED"), ("WAITING", "CANCELLED"),
        ("WAITING", "FAILED"), ("WAITING", "SUCCEEDED"),
        ("PAUSED", "READY"), ("PAUSED", "CANCELLED"), ("PAUSED", "FAILED"),
    ];

    public static TheoryData<string, string> AllPairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var from in TaskState.All)
        {
            foreach (var to in TaskState.All)
            {
                data.Add(from.Name, to.Name);
            }
        }

        return data;
    }

    [Fact]
    public void The_matrix_has_64_distinct_pairs()
    {
        Assert.Equal(64, AllPairs().Count);
        Assert.Equal(64, AllPairs().Select(row => (string)row[0] + ">" + (string)row[1]).Distinct().Count());
    }

    [Fact]
    public void The_frozen_table_has_21_transitions()
    {
        Assert.Equal(21, FrozenTransitions.Count);
    }

    [Fact]
    public void The_engine_table_equals_the_frozen_table_exactly()
    {
        var engine = TaskLifecycle.CanonicalTransitions.Select(t => (t.From.Name, t.To.Name)).ToList();
        Assert.Equal(21, engine.Count);
        Assert.Equal(21, engine.Distinct().Count());
        Assert.True(FrozenTransitions.SetEquals(engine));
    }

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void Each_pair_is_accepted_or_rejected_exactly_as_the_frozen_table_says(string fromName, string toName)
    {
        var from = Fixtures.State(fromName);
        var to = Fixtures.State(toName);
        var snapshot = Fixtures.Snapshot(from);
        var canonical = FrozenTransitions.Contains((fromName, toName));

        Assert.Equal(canonical, TaskLifecycle.IsCanonical(from, to));

        var validContext = Fixtures.ValidContext(snapshot, to);
        var decision = Fixtures.Decide(snapshot, to, validContext);

        if (canonical)
        {
            var accepted = Fixtures.AssertAccepted(decision);
            Assert.Same(from, accepted.From);
            Assert.Same(to, accepted.To);
            Assert.Same(to, accepted.Result.State);
            return;
        }

        var expectedCategory = from.IsTerminal ? ViolationCategory.TerminalSource : ViolationCategory.NonCanonicalTransition;
        Fixtures.AssertRejected(decision, expectedCategory);

        // Rejection is about the pair, not about missing context: a fully populated context changes nothing.
        Fixtures.AssertRejected(Fixtures.Decide(snapshot, to, Fixtures.RichContext()), expectedCategory);
        Fixtures.AssertRejected(Fixtures.Decide(snapshot, to, null), expectedCategory);
    }

    [Fact]
    public void Exactly_21_pairs_are_accepted_and_43_are_rejected()
    {
        var accepted = 0;
        var rejected = 0;
        var terminalSource = 0;
        var selfTransitions = 0;
        var otherNonCanonical = 0;

        foreach (var from in TaskState.All)
        {
            foreach (var to in TaskState.All)
            {
                var snapshot = Fixtures.Snapshot(from);
                var decision = Fixtures.Decide(snapshot, to, Fixtures.ValidContext(snapshot, to));
                if (decision is TransitionAccepted)
                {
                    accepted++;
                    continue;
                }

                rejected++;
                var rejection = Assert.IsType<TransitionRejected>(decision);
                if (from.IsTerminal)
                {
                    terminalSource++;
                    Assert.Equal(ViolationCategory.TerminalSource, rejection.PrimaryCategory);
                }
                else if (ReferenceEquals(from, to))
                {
                    selfTransitions++;
                    Assert.Equal(ViolationCategory.NonCanonicalTransition, rejection.PrimaryCategory);
                }
                else
                {
                    otherNonCanonical++;
                    Assert.Equal(ViolationCategory.NonCanonicalTransition, rejection.PrimaryCategory);
                }
            }
        }

        Assert.Equal(21, accepted);
        Assert.Equal(43, rejected);

        // 24 pairs have a terminal source (3 self + 21 different); 5 non-terminal self pairs; 14 other.
        Assert.Equal(24, terminalSource);
        Assert.Equal(5, selfTransitions);
        Assert.Equal(14, otherNonCanonical);
    }

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void The_pair_result_state_and_execution_record_follow_the_frozen_rules(string fromName, string toName)
    {
        if (!FrozenTransitions.Contains((fromName, toName)))
        {
            return;
        }

        var from = Fixtures.State(fromName);
        var to = Fixtures.State(toName);
        var snapshot = Fixtures.Snapshot(from);
        var accepted = Fixtures.AssertAccepted(Fixtures.Decide(snapshot, to, Fixtures.ValidContext(snapshot, to)));
        var result = accepted.Result;

        Assert.Equal(snapshot.Id, result.Id);

        // Executor and active attempt exist exactly while RUNNING.
        Assert.Equal(toName == "RUNNING", result.Executor is not null);
        Assert.Equal(toName == "RUNNING", result.ActiveAttempt is not null);

        // A Wait Reason exists exactly while WAITING.
        Assert.Equal(toName == "WAITING", result.WaitReason is not null);

        // Leaving RUNNING ends the attempt exactly once.
        var expectedEnded = fromName == "RUNNING" ? snapshot.EndedAttempts.Length + 1 : snapshot.EndedAttempts.Length;
        Assert.Equal(expectedEnded, result.EndedAttempts.Length);
    }
}