using Jarvis.Core.Lifecycle;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

/// <summary>Outcome-Reconciliation WAITING exits. Core validates the supplied disposition; it runs no reconciliation.</summary>
public sealed class ReconciliationTests
{
    private static readonly TaskState[] Exits = [TaskState.Ready, TaskState.Succeeded, TaskState.Failed];

    private static ReconciliationDisposition Matching(TaskState target) =>
        ReferenceEquals(target, TaskState.Ready) ? ReconciliationDisposition.SafeFurtherExecution
        : ReferenceEquals(target, TaskState.Succeeded) ? ReconciliationDisposition.ConfirmedPreviousSuccess
        : ReconciliationDisposition.TerminalUnrecoverableResult;

    private static ReconciliationDispositionEvidence Evidence(ReconciliationDisposition disposition) =>
        new(disposition, Fixtures.Evidence("disposition"));

    private static TaskSnapshot WaitingForReconciliation() =>
        Fixtures.Snapshot(TaskState.Waiting, WaitReason.OutcomeReconciliation);

    public static TheoryData<string, string> TargetsAndDispositions()
    {
        var data = new TheoryData<string, string>();
        foreach (var target in Exits)
        {
            foreach (var disposition in ReconciliationDisposition.All)
            {
                data.Add(target.Name, disposition.Name);
            }
        }

        return data;
    }

    [Fact]
    public void Leaving_an_outcome_reconciliation_wait_without_a_disposition_is_rejected()
    {
        var waiting = WaitingForReconciliation();

        foreach (var target in Exits)
        {
            var context = Fixtures.ValidContext(waiting, target) with { ReconciliationDisposition = null };
            Fixtures.AssertRejected(
                Fixtures.Decide(waiting, target, context),
                ViolationCategory.ReconciliationRestriction,
                "reconciliation.disposition.missing");
            Assert.Same(WaitReason.OutcomeReconciliation, waiting.WaitReason);
        }
    }

    [Theory]
    [MemberData(nameof(TargetsAndDispositions))]
    public void Only_the_resolving_disposition_that_matches_the_target_is_accepted(string targetName, string dispositionName)
    {
        var target = Fixtures.State(targetName);
        var disposition = ReconciliationDisposition.All.Single(d => d.Name == dispositionName);
        var waiting = WaitingForReconciliation();
        var context = Fixtures.ValidContext(waiting, target) with { ReconciliationDisposition = Evidence(disposition) };

        var decision = Fixtures.Decide(waiting, target, context);

        if (ReferenceEquals(disposition, Matching(target)))
        {
            Fixtures.AssertAccepted(decision);
        }
        else if (!disposition.IsResolving)
        {
            Fixtures.AssertRejected(decision, ViolationCategory.ReconciliationRestriction, "reconciliation.disposition.unresolved");
        }
        else
        {
            Fixtures.AssertRejected(decision, ViolationCategory.ReconciliationRestriction, "reconciliation.disposition.mismatch");
        }
    }

    [Fact]
    public void An_unresolved_disposition_never_lets_the_task_leave()
    {
        var waiting = WaitingForReconciliation();

        foreach (var target in Exits)
        {
            var context = Fixtures.ValidContext(waiting, target)
                with { ReconciliationDisposition = Evidence(ReconciliationDisposition.Unresolved) };
            Fixtures.AssertRejected(
                Fixtures.Decide(waiting, target, context),
                ViolationCategory.ReconciliationRestriction,
                "reconciliation.disposition.unresolved");
        }

        // The Task remains WAITING for Outcome Reconciliation.
        Assert.Same(TaskState.Waiting, waiting.State);
        Assert.Same(WaitReason.OutcomeReconciliation, waiting.WaitReason);
    }

    [Fact]
    public void A_forged_disposition_is_rejected_as_undefined()
    {
        var waiting = WaitingForReconciliation();
        var forged = new ReconciliationDispositionEvidence(Fixtures.Forge<ReconciliationDisposition>(), Fixtures.Evidence("x"));
        var context = Fixtures.ValidContext(waiting, TaskState.Ready) with { ReconciliationDisposition = forged };

        Fixtures.AssertRejected(
            Fixtures.Decide(waiting, TaskState.Ready, context),
            ViolationCategory.ReconciliationRestriction,
            "reconciliation.disposition.undefined");
    }

    [Fact]
    public void A_disposition_for_the_wrong_target_is_rejected_even_when_the_rest_of_the_context_is_full()
    {
        var waiting = WaitingForReconciliation();

        // The rich context (without a termination reason, which is inapplicable outside RUNNING)
        // carries SAFE_FURTHER_EXECUTION: it fits READY only.
        var rich = Fixtures.RichContext() with { AttemptTermination = null };
        Fixtures.AssertAccepted(Fixtures.Decide(waiting, TaskState.Ready,
            Fixtures.ValidContext(waiting, TaskState.Ready) with { ReconciliationDisposition = Fixtures.RichContext().ReconciliationDisposition }));
        Fixtures.AssertRejected(
            Fixtures.Decide(waiting, TaskState.Succeeded, rich),
            ViolationCategory.ReconciliationRestriction,
            "reconciliation.disposition.mismatch");
        Fixtures.AssertRejected(
            Fixtures.Decide(waiting, TaskState.Failed, rich),
            ViolationCategory.ReconciliationRestriction,
            "reconciliation.disposition.mismatch");
    }

    [Fact]
    public void Pausing_or_cancelling_an_outcome_reconciliation_wait_needs_no_disposition()
    {
        var waiting = WaitingForReconciliation();

        foreach (var target in new[] { TaskState.Paused, TaskState.Cancelled })
        {
            var context = Fixtures.ValidContext(waiting, target);
            Assert.Null(context.ReconciliationDisposition);
            Fixtures.AssertAccepted(Fixtures.Decide(waiting, target, context));
        }
    }

    [Fact]
    public void The_disposition_is_the_evidence_for_leaving_so_no_extra_goal_or_condition_evidence_is_needed()
    {
        var waiting = WaitingForReconciliation();

        var toSucceeded = Fixtures.ValidContext(waiting, TaskState.Succeeded);
        Assert.Null(toSucceeded.GoalCompleteEvidence);
        Fixtures.AssertAccepted(Fixtures.Decide(waiting, TaskState.Succeeded, toSucceeded));

        var toReady = Fixtures.ValidContext(waiting, TaskState.Ready);
        Assert.Null(toReady.ConditionClearedEvidence);
        Fixtures.AssertAccepted(Fixtures.Decide(waiting, TaskState.Ready, toReady));
    }

    [Fact]
    public void Condition_cleared_evidence_alone_cannot_release_an_outcome_reconciliation_wait()
    {
        var waiting = WaitingForReconciliation();
        var conditionOnly = new TransitionContext
        {
            Timestamp = new Timestamp(1),
            ConditionClearedEvidence = Fixtures.Evidence("cleared"),
        };

        Fixtures.AssertRejected(
            Fixtures.Decide(waiting, TaskState.Ready, conditionOnly),
            ViolationCategory.ReconciliationRestriction,
            "reconciliation.disposition.missing");
    }
}