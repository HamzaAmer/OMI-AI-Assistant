using Jarvis.Core.Identity;
using Jarvis.Core.Operations;

namespace Jarvis.Application.Ports;

/// <summary>The result of loading an Operation.</summary>
public abstract record OperationLoadResult
{
    private protected OperationLoadResult()
    {
    }
}

/// <summary>The Operation exists: its Core value and the opaque revision it was read at.</summary>
public sealed record OperationLoaded(Operation Operation, OperationRevisionToken Revision) : OperationLoadResult;

public sealed record OperationNotFound(OperationId OperationId) : OperationLoadResult;

/// <summary>The result of storing an Operation (creating it, or replacing it at an expected revision).</summary>
public abstract record OperationSaveResult
{
    private protected OperationSaveResult()
    {
    }
}

/// <summary>The Operation was stored; <see cref="NewRevision"/> is the revision to expect for its next save.</summary>
public sealed record OperationSaved(OperationRevisionToken NewRevision) : OperationSaveResult;

/// <summary>Nothing was stored: the Operation changed since it was read, or (for creation) already exists.</summary>
public sealed record OperationConflict(OperationId OperationId) : OperationSaveResult;

/// <summary>Nothing was stored: the referenced Task is no longer at the expected revision.</summary>
public sealed record TaskRevisionConflict(TaskId TaskId) : OperationSaveResult;

/// <summary>
/// Operation Repository Port. It stores and returns Core Operation values and applies no Operation rules; those are Core's.
///
/// Consistency contract: <see cref="CreateAsync"/> and <see cref="SaveAsync"/> succeed only if the Task the Operation belongs to
/// still equals the supplied expected <see cref="StateRevisionToken"/> at the same consistency boundary as the Operation write
/// itself, so an Operation change decided from a stale Task snapshot is never recorded. If the Task has moved on the result is
/// <see cref="TaskRevisionConflict"/>; if the Operation has, <see cref="OperationConflict"/>. Nothing is stored in either case.
/// This states a requirement only: no database, transaction, locking or storage topology is chosen.
/// </summary>
public interface IOperationRepository
{
    Task<OperationLoadResult> LoadAsync(OperationId operationId, CancellationToken cancellationToken = default);

    /// <summary>Stores a brand-new Operation, guarded by the expected revision of its Task.</summary>
    Task<OperationSaveResult> CreateAsync(Operation operation, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default);

    /// <summary>Stores the new value of an existing Operation, guarded by both its own expected revision and its Task's expected revision.</summary>
    Task<OperationSaveResult> SaveAsync(
        Operation operation,
        OperationRevisionToken expectedOperationRevision,
        StateRevisionToken expectedTaskRevision,
        CancellationToken cancellationToken = default);
}
