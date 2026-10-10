using Microsoft.Data.Sqlite;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// The one local SQLite file behind JARVIS state: Tasks, Operations, capability invocations and the execution journal. All SQL stays
/// in the Infrastructure adapters that use it. Connections are short-lived and not pooled, so the file is released when disposed.
/// </summary>
public sealed class SqliteDatabase
{
    private readonly string _connectionString;

    public SqliteDatabase(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = System.IO.Path.GetFullPath(path);
        var directory = System.IO.Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        Path = full;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = full, Pooling = false }.ToString();
        using var connection = Open();
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS tasks (
                id TEXT PRIMARY KEY, revision INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS operations (
                id TEXT PRIMARY KEY, task_id TEXT NOT NULL, revision INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS operations_task ON operations (task_id);
            CREATE TABLE IF NOT EXISTS invocations (
                operation_id TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS executions (
                attempt_id TEXT PRIMARY KEY, task_id TEXT NOT NULL, operation_id TEXT NOT NULL,
                state TEXT NOT NULL, result_json TEXT NULL, evidence TEXT NULL, started_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS pending_approvals (
                id TEXT PRIMARY KEY, owner_id INTEGER NOT NULL, tool TEXT NOT NULL, arguments TEXT NOT NULL, fingerprint TEXT NOT NULL,
                summary TEXT NOT NULL, created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL, state TEXT NOT NULL,
                decided_at INTEGER NULL, decided_by INTEGER NULL);
            """);
    }

    public string Path { get; }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        Execute(connection, "PRAGMA busy_timeout = 5000;");
        return connection;
    }

    internal static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
