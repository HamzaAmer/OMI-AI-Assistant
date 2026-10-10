using Jarvis.Core.Identity;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Application.Ports;

/// <summary>What is known about the outcome of an Operation Attempt that ended with an Unknown Outcome.</summary>
public abstract record OutcomeReconciliationResult
{
    private protected OutcomeReconciliationResult()
    {
    }

    /// <summary>
    /// The outcome was established. The disposition is one of Core's resolving dispositions, and the evidence is what it rests on.
    /// Both reach Core unchanged.
    /// </summary>
    public sealed record Resolved(ReconciliationDisposition Disposition, EvidenceReference Evidence) : OutcomeReconciliationResult;

    /// <summary>Reconciliation was attempted and the outcome is still unknown.</summary>
    public sealed record Unresolved : OutcomeReconciliationResult;

    /// <summary>Reconciliation could not be carried out. Nothing is changed.</summary>
    public sealed record Unavailable : OutcomeReconciliationResult;
}

/// <summary>
/// Obtains the authoritative reconciliation of an Unknown Outcome. It only reports what was established: it retries nothing
/// and executes no capability. Callers of the application cannot supply a disposition or its evidence. No external-system
/// protocol is assumed.
/// </summary>
public interface IOperationOutcomeReconciliationPort
{
    Task<OutcomeReconciliationResult> ReconcileAsync(
        TaskId taskId, OperationId operationId, OperationAttemptId unknownAttemptId, CancellationToken cancellationToken = default);
}
