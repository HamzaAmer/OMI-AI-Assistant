using System.Diagnostics.CodeAnalysis;

namespace Jarvis.Core.Failure;

/// <summary>
/// The four frozen failure classes (carried forward unchanged from Foundation); no class may be added.
/// A classification describes execution-outcome semantics. It is NOT a Task state and this namespace has no
/// dependency on the Task lifecycle: a classification never changes Task state by itself.
/// The properties state only what the frozen text says each class permits; Core performs no retry or orchestration.
/// </summary>
public sealed class FailureClass
{
    private FailureClass(string name, bool isKnownFailure, bool permitsRetryDecision, bool requiresReconciliationWhenDuplicationPossible, bool maySupportTaskLevelFailure)
    {
        Name = name;
        IsKnownFailure = isKnownFailure;
        PermitsRetryDecision = permitsRetryDecision;
        RequiresReconciliationWhenDuplicationPossible = requiresReconciliationWhenDuplicationPossible;
        MaySupportTaskLevelFailure = maySupportTaskLevelFailure;
    }

    public string Name { get; }

    /// <summary>False only for Unknown Outcome, which is neither a failure nor a success.</summary>
    public bool IsKnownFailure { get; }

    /// <summary>True only for Transient Failure: a retry decision may be made. A Policy Failure is never retried blindly.</summary>
    public bool PermitsRetryDecision { get; }

    /// <summary>True only for Unknown Outcome: Outcome Reconciliation is required where harmful duplication is possible.</summary>
    public bool RequiresReconciliationWhenDuplicationPossible { get; }

    /// <summary>True only for Permanent Failure: it may support a Task-level FAILED decision once no valid recovery path exists.</summary>
    public bool MaySupportTaskLevelFailure { get; }

    public static readonly FailureClass TransientFailure = new("TRANSIENT_FAILURE", true, true, false, false);
    public static readonly FailureClass PolicyFailure = new("POLICY_FAILURE", true, false, false, false);
    public static readonly FailureClass UnknownOutcome = new("UNKNOWN_OUTCOME", false, false, true, false);
    public static readonly FailureClass PermanentFailure = new("PERMANENT_FAILURE", true, false, false, true);

    public static IReadOnlyList<FailureClass> All { get; } = [TransientFailure, PolicyFailure, UnknownOutcome, PermanentFailure];

    public static bool IsCanonical([NotNullWhen(true)] FailureClass? failureClass) =>
        failureClass is not null && All.Any(candidate => ReferenceEquals(candidate, failureClass));

    public override string ToString() => Name;
}