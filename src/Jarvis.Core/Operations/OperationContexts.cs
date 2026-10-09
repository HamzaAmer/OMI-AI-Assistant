using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Operations;

// Everything an Operation decision needs from outside, supplied explicitly. Core creates no identity and reads no clock.

/// <summary>Context for registering a new Operation (one logical Action intent) for a RUNNING Task.</summary>
public sealed record RegisterOperationContext
{
    public static RegisterOperationContext Empty { get; } = new();

    /// <summary>The new Operation Identity, generated outside Core.</summary>
    public OperationId? OperationId { get; init; }

    public Timestamp? RegisteredAt { get; init; }
}

/// <summary>Context for starting an Operation Attempt.</summary>
public sealed record StartAttemptContext
{
    public static StartAttemptContext Empty { get; } = new();

    /// <summary>The new Operation Attempt Identity, generated outside Core.</summary>
    public OperationAttemptId? NewAttemptId { get; init; }

    /// <summary>The Task Execution Attempt this try runs under; it must be the Task's active one.</summary>
    public ExecutionAttemptId? ExecutionAttemptId { get; init; }

    public Timestamp? StartedAt { get; init; }

    /// <summary>
    /// Evidence supplied by the application layer that retrying after a Transient Failure is safe (the intent, target and
    /// meaningful parameters are unchanged and the retry is authorized). Core checks presence only.
    /// </summary>
    public EvidenceReference? SafeRetryEvidence { get; init; }

    /// <summary>
    /// Evidence supplied by the application layer that a policy/authorization change makes a retry eligible after a
    /// Policy Failure. Core checks presence only; it is neither the PDP nor the PEP.
    /// </summary>
    public EvidenceReference? PolicyRetryEligibilityEvidence { get; init; }
}

/// <summary>Context for completing the active Operation Attempt.</summary>
public sealed record CompleteAttemptContext
{
    public static CompleteAttemptContext Empty { get; } = new();

    public OperationAttemptId? AttemptId { get; init; }

    public ExecutionResult? Result { get; init; }

    /// <summary>The explicit completion time.</summary>
    public Timestamp? CompletedAt { get; init; }
}

/// <summary>Context for recording the outcome of an Outcome Reconciliation performed elsewhere.</summary>
public sealed record ReconcileContext
{
    public static ReconcileContext Empty { get; } = new();

    public ReconciliationDispositionEvidence? Disposition { get; init; }

    public Timestamp? ReconciledAt { get; init; }
}