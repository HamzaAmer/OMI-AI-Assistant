using Jarvis.Core.Failure;
using Jarvis.Core.Operations;

namespace Jarvis.Core.Tests;

public sealed class OperationRetryTests
{
    private static FailureClass Class(string name) => FailureClass.All.Single(c => c.Name == name);

    // Retry evidence: none, only safe-retry, only policy eligibility, both.
    private static StartAttemptContext WithEvidence(string evidence) => evidence switch
    {
        "none" => OpFx.StartContext("oa-2"),
        "safe" => OpFx.StartContext("oa-2").WithSafeRetry(),
        "policy" => OpFx.StartContext("oa-2").WithPolicyEligibility(),
        "both" => OpFx.StartContext("oa-2").WithSafeRetry().WithPolicyEligibility(),
        _ => throw new ArgumentException(evidence),
    };

    public static TheoryData<string, string, bool> RetryMatrix() => new()
    {
        // Transient: only explicit safe-retry context makes a retry eligible.
        { "TRANSIENT_FAILURE", "none", false },
        { "TRANSIENT_FAILURE", "safe", true },
        { "TRANSIENT_FAILURE", "policy", false },
        { "TRANSIENT_FAILURE", "both", true },
        // Policy: never blindly; only explicit policy/authorization-change context.
        { "POLICY_FAILURE", "none", false },
        { "POLICY_FAILURE", "safe", false },
        { "POLICY_FAILURE", "policy", true },
        { "POLICY_FAILURE", "both", true },
        // Unknown Outcome: no retry until reconciliation, whatever evidence is supplied.
        { "UNKNOWN_OUTCOME", "none", false },
        { "UNKNOWN_OUTCOME", "safe", false },
        { "UNKNOWN_OUTCOME", "policy", false },
        { "UNKNOWN_OUTCOME", "both", false },
        // Permanent: the same Operation is never retried.
        { "PERMANENT_FAILURE", "none", false },
        { "PERMANENT_FAILURE", "safe", false },
        { "PERMANENT_FAILURE", "policy", false },
        { "PERMANENT_FAILURE", "both", false },
    };

    [Theory]
    [MemberData(nameof(RetryMatrix))]
    public void A_retry_is_eligible_only_with_the_context_its_last_failure_class_requires(string className, string evidence, bool eligible)
    {
        var afterFailure = OpFx.AfterFirstAttempt(OpFx.Failed(Class(className)));

        var decision = OpFx.Start(afterFailure, OpFx.RunningTask(), WithEvidence(evidence));

        if (eligible)
        {
            var accepted = OpFx.AssertAccepted(decision);
            Assert.Equal(OpFx.OpAttempt("oa-2"), accepted.Result.ActiveAttempt!.Id);
        }
        else
        {
            Assert.IsType<OperationRejected>(decision);
        }
    }

    [Fact]
    public void A_success_blocks_every_further_attempt_whatever_context_is_supplied()
    {
        var succeeded = OpFx.AfterFirstAttempt(OpFx.Success());

        Assert.True(succeeded.IsSucceeded);
        foreach (var evidence in new[] { "none", "safe", "policy", "both" })
        {
            OpFx.AssertRejected(OpFx.Start(succeeded, OpFx.RunningTask(), WithEvidence(evidence)), OperationViolationCategory.OperationClosed, "operation.succeeded");
        }
    }

    [Fact]
    public void A_transient_failure_without_safe_context_names_the_missing_evidence()
    {
        var afterTransient = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.TransientFailure));

        OpFx.AssertRejected(
            OpFx.Start(afterTransient, OpFx.RunningTask(), WithEvidence("none")),
            OperationViolationCategory.RetryNotEligible,
            "retry.transient.safeContext.missing");
    }

    [Fact]
    public void A_policy_failure_is_never_retried_blindly()
    {
        var afterPolicy = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.PolicyFailure));

        OpFx.AssertRejected(
            OpFx.Start(afterPolicy, OpFx.RunningTask(), WithEvidence("none")),
            OperationViolationCategory.RetryNotEligible,
            "retry.policy.eligibility.missing");
        // Safe-retry context is about transient failures; it does not stand in for a policy change.
        OpFx.AssertRejected(
            OpFx.Start(afterPolicy, OpFx.RunningTask(), WithEvidence("safe")),
            OperationViolationCategory.RetryNotEligible,
            "retry.policy.eligibility.missing");
    }

    [Fact]
    public void A_permanent_failure_closes_the_operation_and_recovery_needs_another_operation()
    {
        var afterPermanent = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.PermanentFailure));

        Assert.True(afterPermanent.IsTerminallyFailed);
        Assert.False(afterPermanent.IsSucceeded);
        OpFx.AssertRejected(
            OpFx.Start(afterPermanent, OpFx.RunningTask(), WithEvidence("both")),
            OperationViolationCategory.OperationClosed,
            "operation.terminallyFailed");

        // Recovery is a different logical Operation.
        OpFx.AssertAccepted(OpFx.Start(OpFx.Fresh("op-recovery"), OpFx.RunningTask(), OpFx.StartContext("oa-1")));
    }

    [Fact]
    public void An_unknown_outcome_blocks_a_retry_without_also_asking_for_retry_evidence()
    {
        var afterUnknown = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.UnknownOutcome));

        Assert.True(afterUnknown.HasUnresolvedUnknownOutcome);
        var rejected = OpFx.AssertRejected(
            OpFx.Start(afterUnknown, OpFx.RunningTask(), WithEvidence("both")),
            OperationViolationCategory.UnresolvedUnknownOutcome,
            "operation.unknownOutcome.unresolved");
        Assert.Single(rejected.Violations);
    }

    [Fact]
    public void Retry_evidence_is_checked_for_presence_only_because_core_is_neither_pdp_nor_pep()
    {
        var afterTransient = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.TransientFailure));

        foreach (var reference in new[] { "allow", "deny", "anything" })
        {
            var context = OpFx.StartContext("oa-2") with { SafeRetryEvidence = Fixtures.Evidence(reference) };
            OpFx.AssertAccepted(OpFx.Start(afterTransient, OpFx.RunningTask(), context));
        }
    }

    [Fact]
    public void Retries_continue_while_failures_are_transient_and_stop_at_the_first_closing_result()
    {
        var operation = OpFx.Fresh();
        operation = OpFx.Completed(OpFx.Started(operation, "oa-1"), "oa-1", OpFx.Failed(FailureClass.TransientFailure));
        operation = OpFx.Completed(OpFx.Started(operation, "oa-2", safeRetry: true), "oa-2", OpFx.Failed(FailureClass.PolicyFailure));
        operation = OpFx.Completed(OpFx.Started(operation, "oa-3", policyEligibility: true), "oa-3", OpFx.Failed(FailureClass.TransientFailure));
        operation = OpFx.Completed(OpFx.Started(operation, "oa-4", safeRetry: true), "oa-4", OpFx.Success());

        Assert.True(operation.IsSucceeded);
        Assert.Equal(4, operation.CompletedAttempts.Length);
        OpFx.AssertRejected(OpFx.Start(operation, OpFx.RunningTask(), WithEvidence("both")), OperationViolationCategory.OperationClosed);
    }
}