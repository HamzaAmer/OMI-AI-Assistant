using Omi.Core.Failure;
using Omi.Core.Identity;
using Omi.Core.Reconciliation;

namespace Omi.Core.Operations;

// The records an Operation holds. Plain immutable values: building one does not validate it, so a stored Operation
// loaded from outside can be represented and then judged by Operation.Validate / OperationExecution.

/// <summary>The one Operation Attempt currently in flight, and the Task Execution Attempt it belongs to.</summary>
public sealed record ActiveOperationAttempt(OperationAttemptId Id, ExecutionAttemptId ExecutionAttemptId, Timestamp StartedAt);

/// <summary>A finished Operation Attempt with its known Execution Result.</summary>
public sealed record CompletedOperationAttempt(
    OperationAttemptId Id,
    ExecutionAttemptId ExecutionAttemptId,
    Timestamp StartedAt,
    Timestamp CompletedAt,
    ExecutionResult Result);

/// <summary>The Reconciliation Disposition recorded for an Operation Attempt whose outcome was unknown.</summary>
public sealed record OperationReconciliation(OperationAttemptId AttemptId, ReconciliationDispositionEvidence Evidence, Timestamp ReconciledAt);