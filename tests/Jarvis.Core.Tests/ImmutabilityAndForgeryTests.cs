using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

public sealed class ImmutabilityAndForgeryTests
{
    private static void AssertReadOnly<T>(IReadOnlyList<T> list)
    {
        Assert.NotEmpty(list);
        Assert.False(list is T[], "exposed as a mutable array");
        if (list is IList<T> mutable)
        {
            Assert.True(mutable.IsReadOnly);
            Assert.Throws<NotSupportedException>(() => mutable.Add(list[0]));
            Assert.Throws<NotSupportedException>(() => mutable[0] = list[1]);
            Assert.Throws<NotSupportedException>(() => mutable.Clear());
        }
    }

    [Fact]
    public void The_exposed_closed_sets_and_the_transition_table_cannot_be_mutated_by_callers()
    {
        AssertReadOnly(TaskState.All);
        AssertReadOnly(TaskLifecycle.CanonicalTransitions);
        AssertReadOnly(WaitReason.Known);
        AssertReadOnly(AttemptTerminationReason.All);
        AssertReadOnly(ReconciliationDisposition.All);
    }

    [Fact]
    public void A_snapshot_copies_the_ended_attempts_it_is_given()
    {
        var source = new List<ExecutionAttemptId> { Fixtures.Attempt("a-1") };
        var snapshot = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Ready, null, null, null, source);

        source.Add(Fixtures.Attempt("a-2"));
        source.Clear();

        Assert.Equal([Fixtures.Attempt("a-1")], snapshot.EndedAttempts.ToArray());
    }

    [Fact]
    public void Snapshots_decisions_identities_and_reasons_expose_no_setters()
    {
        Type[] immutable =
        [
            typeof(TaskSnapshot), typeof(TransitionAccepted), typeof(TransitionRejected),
            typeof(TaskId), typeof(ExecutionAttemptId), typeof(ExecutorReference), typeof(EvidenceReference),
            typeof(WaitReason), typeof(TaskState), typeof(AttemptTerminationReason), typeof(ReconciliationDisposition),
        ];

        foreach (var type in immutable)
        {
            // Init-only and settable properties both have a set accessor; none is allowed.
            Assert.All(
                type.GetProperties().Where(property => property.DeclaringType == type),
                property => Assert.True(property.SetMethod is null, $"{type.Name}.{property.Name} has a setter"));
        }
    }

    [Fact]
    public void Only_core_can_construct_decisions()
    {
        Assert.Empty(typeof(TransitionAccepted).GetConstructors());
        Assert.Empty(typeof(TransitionRejected).GetConstructors());
    }

    [Fact]
    public void A_decision_cannot_be_edited_into_a_different_decision()
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        var accepted = Fixtures.AssertAccepted(Fixtures.Decide(ready, TaskState.Running, Fixtures.ValidContext(ready, TaskState.Running)));

        // A with-expression can copy but, with no settable members, cannot change anything.
        var copy = accepted with { };
        Assert.Equal(accepted, copy);
        Assert.Same(accepted.Result, copy.Result);
    }

    [Fact]
    public void Identity_equality_is_by_value_within_a_kind_and_never_across_kinds()
    {
        Assert.Equal(TaskId.Create("same"), TaskId.Create("same"));
        Assert.Equal(TaskId.Create("same").GetHashCode(), TaskId.Create("same").GetHashCode());
        Assert.NotEqual(TaskId.Create("a"), TaskId.Create("b"));
        Assert.Single(new HashSet<ExecutionAttemptId> { Fixtures.Attempt("x"), Fixtures.Attempt("x") });
        Assert.Equal(2, new HashSet<ExecutorReference> { Fixtures.Executor("x"), Fixtures.Executor("y") }.Count);

        Assert.False(((object)TaskId.Create("same")).Equals(EvidenceReference.Create("same")));
        Assert.False(((object)Fixtures.Attempt("same")).Equals(Fixtures.Executor("same")));
    }

    [Fact]
    public void Snapshot_equality_considers_every_field()
    {
        var baseline = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Running, null, Fixtures.Executor("e"), Fixtures.Attempt("a"), [Fixtures.Attempt("old")]);
        var same = new TaskSnapshot(TaskId.Create("task-1"), TaskState.Running, null, Fixtures.Executor("e"), Fixtures.Attempt("a"), [Fixtures.Attempt("old")]);

        Assert.Equal(baseline, same);
        Assert.Equal(baseline.GetHashCode(), same.GetHashCode());

        TaskSnapshot[] different =
        [
            new(TaskId.Create("other"), TaskState.Running, null, Fixtures.Executor("e"), Fixtures.Attempt("a"), [Fixtures.Attempt("old")]),
            new(Fixtures.TaskIdentity, TaskState.Ready, null, Fixtures.Executor("e"), Fixtures.Attempt("a"), [Fixtures.Attempt("old")]),
            new(Fixtures.TaskIdentity, TaskState.Running, null, Fixtures.Executor("z"), Fixtures.Attempt("a"), [Fixtures.Attempt("old")]),
            new(Fixtures.TaskIdentity, TaskState.Running, null, Fixtures.Executor("e"), Fixtures.Attempt("z"), [Fixtures.Attempt("old")]),
            new(Fixtures.TaskIdentity, TaskState.Running, null, Fixtures.Executor("e"), Fixtures.Attempt("a"), [Fixtures.Attempt("older")]),
            new(Fixtures.TaskIdentity, TaskState.Running, null, Fixtures.Executor("e"), Fixtures.Attempt("a"), null),
            new(Fixtures.TaskIdentity, TaskState.Waiting, WaitReason.Dependency, null, null, [Fixtures.Attempt("old")]),
        ];

        Assert.All(different, other => Assert.NotEqual(baseline, other));
    }

    [Fact]
    public void A_forged_task_state_never_survives_into_a_decision()
    {
        var forged = Fixtures.Forge<TaskState>();

        foreach (var source in TaskState.All)
        {
            var snapshot = Fixtures.Snapshot(source);
            var toForged = Fixtures.Decide(snapshot, forged, Fixtures.RichContext());
            Assert.IsType<TransitionRejected>(toForged);
        }

        var fromForged = new TaskSnapshot(Fixtures.TaskIdentity, forged, null, null, null, null);
        foreach (var target in TaskState.All)
        {
            Assert.IsType<TransitionRejected>(Fixtures.Decide(fromForged, target, Fixtures.RichContext()));
        }

        Assert.DoesNotContain(forged, TaskState.All);
        Assert.Empty(typeof(TaskState).GetConstructors());
    }

    [Fact]
    public void Every_accepted_result_in_a_full_sweep_is_consistent_and_never_retains_a_stale_executor_or_attempt()
    {
        foreach (var transition in TaskLifecycle.CanonicalTransitions)
        {
            var snapshot = Fixtures.Snapshot(transition.From);
            var accepted = Fixtures.AssertAccepted(
                Fixtures.Decide(snapshot, transition.To, Fixtures.ValidContext(snapshot, transition.To)));

            Assert.Empty(accepted.Result.Validate());
            if (!ReferenceEquals(transition.To, TaskState.Running))
            {
                Assert.Null(accepted.Result.Executor);
                Assert.Null(accepted.Result.ActiveAttempt);
            }
        }
    }
}