using Jarvis.Core.Facts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Operations;

// The Operation-side Core facts named by the frozen design. Each describes a change Core has already decided.

/// <summary>An Operation (one logical Action intent) was registered for a Task.</summary>
public sealed record OperationRegistered : CoreFact
{
    internal OperationRegistered(TaskId taskId, Timestamp occurredAt, OperationId operationId) : base(taskId, occurredAt) => OperationId = operationId;

    public OperationId OperationId { get; }
}

/// <summary>An Operation Attempt started under a Task Execution Attempt.</summary>
public sealed record OperationAttemptStarted : CoreFact
{
    internal OperationAttemptStarted(TaskId taskId, Timestamp occurredAt, OperationId operationId, OperationAttemptId attemptId, ExecutionAttemptId executionAttemptId)
        : base(taskId, occurredAt)
    {
        OperationId = operationId;
        AttemptId = attemptId;
        ExecutionAttemptId = executionAttemptId;
    }

    public OperationId OperationId { get; }

    public OperationAttemptId AttemptId { get; }

    public ExecutionAttemptId ExecutionAttemptId { get; }
}

/// <summary>An Operation Attempt concluded. The classification is null for a success.</summary>
public sealed record OperationAttemptConcluded : CoreFact
{
    internal OperationAttemptConcluded(
        TaskId taskId,
        Timestamp occurredAt,
        OperationId operationId,
        OperationAttemptId attemptId,
        ExecutionAttemptId executionAttemptId,
        FailureClass? classification)
        : base(taskId, occurredAt)
    {
        OperationId = operationId;
        AttemptId = attemptId;
        ExecutionAttemptId = executionAttemptId;
        Classification = classification;
    }

    public OperationId OperationId { get; }

    public OperationAttemptId AttemptId { get; }

    public ExecutionAttemptId ExecutionAttemptId { get; }

    /// <summary>The Execution Result classification; null when the attempt succeeded.</summary>
    public FailureClass? Classification { get; }
}

/// <summary>An attempt's outcome is unknown: Outcome Reconciliation is required before the Operation continues.</summary>
public sealed record UnknownOutcomeRecorded : CoreFact
{
    internal UnknownOutcomeRecorded(TaskId taskId, Timestamp occurredAt, OperationId operationId, OperationAttemptId attemptId)
        : base(taskId, occurredAt)
    {
        OperationId = operationId;
        AttemptId = attemptId;
    }

    public OperationId OperationId { get; }

    public OperationAttemptId AttemptId { get; }
}

/// <summary>An Outcome Reconciliation disposition was recorded for an attempt whose outcome was unknown.</summary>
public sealed record OutcomeReconciliationRecorded : CoreFact
{
    internal OutcomeReconciliationRecorded(TaskId taskId, Timestamp occurredAt, OperationId operationId, OperationAttemptId attemptId, ReconciliationDisposition disposition)
        : base(taskId, occurredAt)
    {
        OperationId = operationId;
        AttemptId = attemptId;
        Disposition = disposition;
    }

    public OperationId OperationId { get; }

    public OperationAttemptId AttemptId { get; }

    public ReconciliationDisposition Disposition { get; }
}