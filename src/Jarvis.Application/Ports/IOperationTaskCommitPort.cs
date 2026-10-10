using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Application.Ports;

/// <summary>The result of an atomic Operation + Task commit.</summary>
public abstract record OperationTaskCommitResult
{
    private protected OperationTaskCommitResult()
    {
    }

    /// <summary>Both aggregates were stored; each new revision is the one to expect next.</summary>
    public sealed record Committed(OperationRevisionToken NewOperationRevision, StateRevisionToken NewTaskRevision) : OperationTaskCommitResult;

    /// <summary>Nothing was stored: the Operation is no longer at the expected revision.</summary>
    public sealed record OperationConflict : OperationTaskCommitResult;

    /// <summary>Nothing was stored: the Task is no longer at the expected revision.</summary>
    public sealed record TaskConflict : OperationTaskCommitResult;
}

/// <summary>
/// Commits an updated Operation and an updated Task together. Semantic guarantee: either both updates are stored at the same
/// consistency boundary, or neither is. It is used only when a mandatory Core cross-aggregate requirement must be satisfied
/// (an Unknown Outcome requires the Task to move RUNNING to WAITING in the same decision). No database, transaction technology,
/// locking, distributed transaction or storage topology is chosen.
/// </summary>
public interface IOperationTaskCommitPort
{
    Task<OperationTaskCommitResult> CommitAsync(
        Operation operation,
        TaskSnapshot task,
        OperationRevisionToken expectedOperationRevision,
        StateRevisionToken expectedTaskRevision,
        CancellationToken cancellationToken = default);
}
