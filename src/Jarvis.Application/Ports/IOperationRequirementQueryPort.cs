using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>Whether a Task has an Operation that would oblige it to wait for Outcome Reconciliation if it ran.</summary>
public abstract record OperationRequirementResult
{
    private protected OperationRequirementResult()
    {
    }

    public sealed record Clear : OperationRequirementResult;

    /// <summary>Some Operation of the Task has an unresolved Unknown Outcome.</summary>
    public sealed record OutcomeReconciliationPending : OperationRequirementResult;

    /// <summary>It could not be determined. This blocks like <see cref="OutcomeReconciliationPending"/>.</summary>
    public sealed record Unavailable : OperationRequirementResult;
}

/// <summary>
/// Answers, for a Task, whether any of its Operations has an unresolved Unknown Outcome. Used to keep such a Task from
/// re-entering RUNNING. It assumes no database or query technology.
/// </summary>
public interface IOperationRequirementQueryPort
{
    Task<OperationRequirementResult> QueryAsync(TaskId taskId, CancellationToken cancellationToken = default);
}
