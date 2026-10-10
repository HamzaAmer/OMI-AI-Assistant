using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.Ports;

/// <summary>The result of loading a Task.</summary>
public abstract record TaskLoadResult
{
    private protected TaskLoadResult()
    {
    }
}

/// <summary>The Task exists: its Core snapshot and the opaque revision it was read at.</summary>
public sealed record TaskLoaded(TaskSnapshot Snapshot, StateRevisionToken Revision) : TaskLoadResult;

/// <summary>No Task with this identity is stored.</summary>
public sealed record TaskNotFound(TaskId TaskId) : TaskLoadResult;

/// <summary>The result of storing a Task (creating it, or replacing it at an expected revision).</summary>
public abstract record TaskSaveResult
{
    private protected TaskSaveResult()
    {
    }
}

/// <summary>The Task was stored; <see cref="NewRevision"/> is the revision to expect for the next save.</summary>
public sealed record TaskSaved(StateRevisionToken NewRevision) : TaskSaveResult;

/// <summary>
/// Nothing was stored because the Task was changed by someone else since it was read (stale or concurrent update), or
/// because it was to be created and already exists. This is an expected outcome of concurrent work, not an error, and it is
/// an application concern: Core knows nothing of it.
/// </summary>
public sealed record TaskSaveConflict(TaskId TaskId) : TaskSaveResult;

/// <summary>
/// Task Repository Port. The Task Service is the system of record for Tasks; Core persists nothing. A repository stores and
/// returns Core snapshots as values and applies no lifecycle rules; those are Core's. Each load returns a
/// <see cref="StateRevisionToken"/>, and a save must present the token it expects: if the stored Task has moved on, the
/// repository returns a conflict and stores nothing, so two decisions computed from one stale state are never both recorded.
/// No database, locking or concurrency technology is assumed.
/// </summary>
public interface ITaskRepository
{
    /// <summary>Loads a Task and the revision it was read at.</summary>
    Task<TaskLoadResult> LoadAsync(TaskId taskId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the new snapshot of an existing Task if and only if the stored revision still equals
    /// <paramref name="expectedRevision"/>; otherwise returns a conflict and stores nothing.
    /// </summary>
    Task<TaskSaveResult> SaveAsync(TaskSnapshot snapshot, StateRevisionToken expectedRevision, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a brand-new Task. A Task has no revision before its first save, so there is none to expect; if a Task with this
    /// identity already exists the result is a conflict and nothing is stored.
    /// </summary>
    Task<TaskSaveResult> CreateAsync(TaskSnapshot snapshot, CancellationToken cancellationToken = default);
}