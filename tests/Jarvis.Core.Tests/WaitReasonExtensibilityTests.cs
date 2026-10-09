using Jarvis.Core.Lifecycle;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

/// <summary>Wait Reasons are non-exhaustive in the frozen architecture: new valid reasons must work without changing Core.</summary>
public sealed class WaitReasonExtensibilityTests
{
    public static TheoryData<string?> InvalidNames() =>
        new() { null, "", " ", "\t", "TWO WORDS", "tab\there", "line\nbreak", " LEADING", "TRAILING ", "ctrl\u0001char" };

    public static TheoryData<string> ValidCustomNames() =>
        new() { "VENDOR_HOLD", "vendor-hold", "x", "legal.review.pending", "REVIEW_2", "OUTCOME_RECONCILIATION_EXTRA" };

    public static TheoryData<string> CaseVariantsOfBuiltIns() =>
        new() { "outcome_reconciliation", "Outcome_Reconciliation", "dependency", "Approval", "human_input" };

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public void Invalid_names_are_rejected(string? name)
    {
        Assert.False(WaitReason.TryCreate(name, out var reason));
        Assert.Null(reason);
        Assert.Throws<ArgumentException>(() => WaitReason.Create(name!));
    }

    [Theory]
    [MemberData(nameof(CaseVariantsOfBuiltIns))]
    public void A_case_variant_of_a_built_in_cannot_be_created_to_sidestep_its_rules(string name)
    {
        Assert.False(WaitReason.TryCreate(name, out _));
    }

    [Theory]
    [MemberData(nameof(ValidCustomNames))]
    public void A_new_valid_reason_can_be_created_and_is_an_ordinary_reason(string name)
    {
        Assert.True(WaitReason.TryCreate(name, out var reason));
        Assert.Equal(name, reason.Name);
        Assert.True(WaitReason.IsValid(reason));
        Assert.False(reason.IsOutcomeReconciliation);
        Assert.DoesNotContain(reason, WaitReason.Known);
    }

    [Fact]
    public void Built_in_names_return_the_built_in_instances_and_only_one_is_outcome_reconciliation()
    {
        foreach (var known in WaitReason.Known)
        {
            Assert.True(WaitReason.TryCreate(known.Name, out var created));
            Assert.Same(known, created);
        }

        Assert.Same(WaitReason.OutcomeReconciliation, WaitReason.Create("OUTCOME_RECONCILIATION"));
        Assert.True(WaitReason.Create("OUTCOME_RECONCILIATION").IsOutcomeReconciliation);
        Assert.Single(WaitReason.Known, reason => reason.IsOutcomeReconciliation);
    }

    [Fact]
    public void Reasons_compare_by_value()
    {
        var first = WaitReason.Create("VENDOR_HOLD");
        var second = WaitReason.Create("VENDOR_HOLD");

        Assert.NotSame(first, second);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, WaitReason.Create("OTHER_HOLD"));
        Assert.NotEqual(first, WaitReason.Dependency);
    }

    [Fact]
    public void A_forged_reason_is_not_valid()
    {
        Assert.False(WaitReason.IsValid(null));
        Assert.False(WaitReason.IsValid(Fixtures.Forge<WaitReason>()));
    }

    [Theory]
    [MemberData(nameof(ValidCustomNames))]
    public void A_new_reason_works_end_to_end_without_changing_the_task_state_model(string name)
    {
        var custom = WaitReason.Create(name);
        var running = Fixtures.Snapshot(TaskState.Running);

        var waiting = Fixtures.AssertAccepted(Fixtures.Decide(
            running, TaskState.Waiting, Fixtures.ValidContext(running, TaskState.Waiting) with { WaitReason = custom })).Result;

        Assert.Equal(custom, waiting.WaitReason);
        Assert.Same(TaskState.Waiting, waiting.State);
        Assert.Null(waiting.Executor);
        Assert.Empty(waiting.Validate());

        // Every way out of WAITING works with the ordinary evidence and no reconciliation evidence.
        foreach (var target in new[] { TaskState.Ready, TaskState.Succeeded, TaskState.Failed, TaskState.Paused, TaskState.Cancelled })
        {
            var context = Fixtures.ValidContext(waiting, target);
            Assert.Null(context.ReconciliationDisposition);

            var accepted = Fixtures.AssertAccepted(Fixtures.Decide(waiting, target, context));
            Assert.Null(accepted.Result.WaitReason);
        }

        // WAITING to READY still needs this reason's condition-cleared evidence.
        Fixtures.AssertRejected(
            Fixtures.Decide(waiting, TaskState.Ready, Fixtures.ValidContext(waiting, TaskState.Ready) with { ConditionClearedEvidence = null }),
            ViolationCategory.MissingOrMalformedContext,
            "context.conditionCleared.missing");

        // The eight Task states are untouched.
        Assert.Equal(8, TaskState.All.Count);
    }

    [Fact]
    public void Only_outcome_reconciliation_triggers_reconciliation_rules()
    {
        var reasons = WaitReason.Known.Concat([WaitReason.Create("VENDOR_HOLD"), WaitReason.Create("OUTCOME_RECONCILIATION_EXTRA")]);

        foreach (var reason in reasons)
        {
            var waiting = Fixtures.Snapshot(TaskState.Waiting, reason);
            var withoutDisposition = Fixtures.ValidContext(waiting, TaskState.Failed);

            var decision = Fixtures.Decide(waiting, TaskState.Failed, withoutDisposition with { ReconciliationDisposition = null });
            if (reason.IsOutcomeReconciliation)
            {
                Fixtures.AssertRejected(decision, ViolationCategory.ReconciliationRestriction, "reconciliation.disposition.missing");
            }
            else
            {
                Fixtures.AssertAccepted(decision);
            }
        }
    }

    [Fact]
    public void A_created_outcome_reconciliation_reason_triggers_the_same_rules_as_the_built_in()
    {
        var viaCreate = WaitReason.Create("OUTCOME_RECONCILIATION");
        var waiting = Fixtures.Snapshot(TaskState.Waiting, viaCreate);

        Fixtures.AssertRejected(
            Fixtures.Decide(waiting, TaskState.Ready, new TransitionContext { Timestamp = new Timestamp(1), ConditionClearedEvidence = Fixtures.Evidence("c") }),
            ViolationCategory.ReconciliationRestriction,
            "reconciliation.disposition.missing");
    }

    [Fact]
    public void Snapshots_with_equal_custom_reasons_are_equal()
    {
        var first = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Waiting, WaitReason.Create("VENDOR_HOLD"), null, null, null);
        var second = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Waiting, WaitReason.Create("VENDOR_HOLD"), null, null, null);
        var different = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Waiting, WaitReason.Create("OTHER_HOLD"), null, null, null);

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, different);
    }
}