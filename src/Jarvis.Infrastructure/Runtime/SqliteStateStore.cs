using Jarvis.Application.Ports;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Microsoft.Data.Sqlite;

namespace Jarvis.Infrastructure.Runtime;

internal sealed class SqliteTaskRevision(long value) : StateRevisionToken
{
    public long Value { get; } = value;
}

internal sealed class SqliteOperationRevision(long value) : OperationRevisionToken
{
    public long Value { get; } = value;
}

/// <summary>
/// The local durable store for Tasks and Operations, implementing the Application repository ports on SQLite. A revision number per
/// row is the opaque token: a write succeeds only if the stored revision still equals the expected one. Operation writes also check
/// the Task revision inside the same transaction, and the Operation + Task commit updates both rows in one transaction or neither.
/// The store applies no lifecycle rules; those are Core's.
/// </summary>
public sealed class SqliteStateStore(SqliteDatabase database) : ITaskRepository, IOperationRepository, IOperationTaskCommitPort
{
    private const int ConstraintViolation = 19;

    // ---- Tasks ----

    public Task<TaskLoadResult> LoadAsync(TaskId taskId, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = Command(connection, "SELECT revision, json FROM tasks WHERE id = $id", ("$id", taskId.Value));
        using var reader = command.ExecuteReader();
        TaskLoadResult result = reader.Read()
            ? new TaskLoaded(SnapshotJson.TaskFromJson(reader.GetString(1)), new SqliteTaskRevision(reader.GetInt64(0)))
            : new TaskNotFound(taskId);
        return Task.FromResult(result);
    }

    public Task<TaskSaveResult> CreateAsync(TaskSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        try
        {
            using var command = Command(connection, "INSERT INTO tasks (id, revision, json) VALUES ($id, 1, $json)",
                ("$id", snapshot.Id.Value), ("$json", SnapshotJson.ToJson(snapshot)));
            command.ExecuteNonQuery();
            return Task.FromResult<TaskSaveResult>(new TaskSaved(new SqliteTaskRevision(1)));
        }
        catch (SqliteException failure) when (failure.SqliteErrorCode == ConstraintViolation)
        {
            return Task.FromResult<TaskSaveResult>(new TaskSaveConflict(snapshot.Id));
        }
    }

    public Task<TaskSaveResult> SaveAsync(TaskSnapshot snapshot, StateRevisionToken expectedRevision, CancellationToken cancellationToken = default)
    {
        var expected = Revision(expectedRevision);
        using var connection = database.Open();
        using var command = Command(connection, "UPDATE tasks SET json = $json, revision = revision + 1 WHERE id = $id AND revision = $rev",
            ("$json", SnapshotJson.ToJson(snapshot)), ("$id", snapshot.Id.Value), ("$rev", expected));
        TaskSaveResult result = command.ExecuteNonQuery() == 1
            ? new TaskSaved(new SqliteTaskRevision(expected + 1))
            : new TaskSaveConflict(snapshot.Id);
        return Task.FromResult(result);
    }

    // ---- Operations ----

    public Task<OperationLoadResult> LoadAsync(OperationId operationId, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = Command(connection, "SELECT revision, json FROM operations WHERE id = $id", ("$id", operationId.Value));
        using var reader = command.ExecuteReader();
        OperationLoadResult result = reader.Read()
            ? new OperationLoaded(SnapshotJson.OperationFromJson(reader.GetString(1)), new SqliteOperationRevision(reader.GetInt64(0)))
            : new OperationNotFound(operationId);
        return Task.FromResult(result);
    }

    public Task<OperationSaveResult> CreateAsync(Operation operation, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default)
    {
        var expectedTask = Revision(expectedTaskRevision);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        if (TaskRevisionOf(connection, transaction, operation.TaskId) != expectedTask)
        {
            return Task.FromResult<OperationSaveResult>(new TaskRevisionConflict(operation.TaskId));
        }

        try
        {
            using var insert = Command(connection, "INSERT INTO operations (id, task_id, revision, json) VALUES ($id, $task, 1, $json)",
                ("$id", operation.Id.Value), ("$task", operation.TaskId.Value), ("$json", SnapshotJson.ToJson(operation)));
            insert.Transaction = transaction;
            insert.ExecuteNonQuery();
        }
        catch (SqliteException failure) when (failure.SqliteErrorCode == ConstraintViolation)
        {
            return Task.FromResult<OperationSaveResult>(new OperationConflict(operation.Id));
        }

        transaction.Commit();
        return Task.FromResult<OperationSaveResult>(new OperationSaved(new SqliteOperationRevision(1)));
    }

    public Task<OperationSaveResult> SaveAsync(
        Operation operation,
        OperationRevisionToken expectedOperationRevision,
        StateRevisionToken expectedTaskRevision,
        CancellationToken cancellationToken = default)
    {
        var expectedOperation = Revision(expectedOperationRevision);
        var expectedTask = Revision(expectedTaskRevision);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        if (TaskRevisionOf(connection, transaction, operation.TaskId) != expectedTask)
        {
            return Task.FromResult<OperationSaveResult>(new TaskRevisionConflict(operation.TaskId));
        }

        if (UpdateOperation(connection, transaction, operation, expectedOperation) != 1)
        {
            return Task.FromResult<OperationSaveResult>(new OperationConflict(operation.Id));
        }

        transaction.Commit();
        return Task.FromResult<OperationSaveResult>(new OperationSaved(new SqliteOperationRevision(expectedOperation + 1)));
    }

    // ---- Atomic Operation + Task ----

    public Task<OperationTaskCommitResult> CommitAsync(
        Operation operation,
        TaskSnapshot task,
        OperationRevisionToken expectedOperationRevision,
        StateRevisionToken expectedTaskRevision,
        CancellationToken cancellationToken = default)
    {
        var expectedOperation = Revision(expectedOperationRevision);
        var expectedTask = Revision(expectedTaskRevision);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();

        using (var updateTask = Command(connection, "UPDATE tasks SET json = $json, revision = revision + 1 WHERE id = $id AND revision = $rev",
            ("$json", SnapshotJson.ToJson(task)), ("$id", task.Id.Value), ("$rev", expectedTask)))
        {
            updateTask.Transaction = transaction;
            if (updateTask.ExecuteNonQuery() != 1)
            {
                return Task.FromResult<OperationTaskCommitResult>(new OperationTaskCommitResult.TaskConflict());
            }
        }

        if (UpdateOperation(connection, transaction, operation, expectedOperation) != 1)
        {
            return Task.FromResult<OperationTaskCommitResult>(new OperationTaskCommitResult.OperationConflict());
        }

        transaction.Commit();
        return Task.FromResult<OperationTaskCommitResult>(
            new OperationTaskCommitResult.Committed(new SqliteOperationRevision(expectedOperation + 1), new SqliteTaskRevision(expectedTask + 1)));
    }

    // ---- Queries used by the local adapters ----

    public IReadOnlyList<Operation> OperationsOf(TaskId taskId)
    {
        using var connection = database.Open();
        using var command = Command(connection, "SELECT json FROM operations WHERE task_id = $task", ("$task", taskId.Value));
        using var reader = command.ExecuteReader();
        var result = new List<Operation>();
        while (reader.Read())
        {
            result.Add(SnapshotJson.OperationFromJson(reader.GetString(0)));
        }

        return result;
    }

    private static int UpdateOperation(SqliteConnection connection, SqliteTransaction transaction, Operation operation, long expectedRevision)
    {
        using var command = Command(connection, "UPDATE operations SET json = $json, revision = revision + 1 WHERE id = $id AND revision = $rev",
            ("$json", SnapshotJson.ToJson(operation)), ("$id", operation.Id.Value), ("$rev", expectedRevision));
        command.Transaction = transaction;
        return command.ExecuteNonQuery();
    }

    private static long? TaskRevisionOf(SqliteConnection connection, SqliteTransaction transaction, TaskId taskId)
    {
        using var command = Command(connection, "SELECT revision FROM tasks WHERE id = $id", ("$id", taskId.Value));
        command.Transaction = transaction;
        return command.ExecuteScalar() is long revision ? revision : null;
    }

    private static long Revision(StateRevisionToken token) =>
        token is SqliteTaskRevision revision ? revision.Value : throw new ArgumentException("This revision token was not issued by this store.", nameof(token));

    private static long Revision(OperationRevisionToken token) =>
        token is SqliteOperationRevision revision ? revision.Value : throw new ArgumentException("This revision token was not issued by this store.", nameof(token));

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}
