namespace Jarvis.Core.Lifecycle;

/// <summary>Conceptual rejection categories for Task lifecycle decisions (not an exhaustive error taxonomy).</summary>
public enum ViolationCategory
{
    /// <summary>The (source, target) pair is not one of the 21 canonical transitions.</summary>
    NonCanonicalTransition,

    /// <summary>The source Task is SUCCEEDED, FAILED or CANCELLED.</summary>
    TerminalSource,

    /// <summary>Required transition context is missing or does not fit the transition.</summary>
    MissingOrMalformedContext,

    /// <summary>A Primary Task Executor / active Task Execution Attempt rule would be broken.</summary>
    ExecutorAttemptRuleViolation,

    /// <summary>Outcome Reconciliation requires a resolving, matching Reconciliation Disposition.</summary>
    ReconciliationRestriction,

    /// <summary>PAUSE / RESUME / CANCEL control context, or RUNNING to PAUSED boundary evidence, is missing.</summary>
    MissingControlEvidence,

    /// <summary>The supplied current Task already violates a Core invariant.</summary>
    InconsistentInputState,
}

/// <summary>A structured reason for rejection: a category and a stable rule identifier.</summary>
public sealed record Violation(ViolationCategory Category, string Rule);