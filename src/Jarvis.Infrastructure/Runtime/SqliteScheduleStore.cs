using System.Text.Json;
using System.Text.Json.Serialization;
using Jarvis.Scheduling;
using Microsoft.Data.Sqlite;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// SQLite persistence of schedules and occurrences in the runtime's one database. The occurrence table is unique on
/// (task, scheduled instant); a claim writes the occurrence and the task's advanced next time in one transaction guarded by the
/// task's version, so a duplicate scan or a stale writer changes nothing. Queries are indexed and bounded.
/// </summary>
public sealed class SqliteScheduleStore : IScheduleStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly SqliteDatabase _database;

    public SqliteScheduleStore(SqliteDatabase database)
    {
        _database = database;
        using var connection = _database.Open();
        SqliteDatabase.Execute(connection, """
            CREATE TABLE IF NOT EXISTS schedules (
                id TEXT PRIMARY KEY, ref INTEGER NOT NULL UNIQUE, version INTEGER NOT NULL, status TEXT NOT NULL,
                next_utc INTEGER NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS schedules_due ON schedules (status, next_utc);
            CREATE TABLE IF NOT EXISTS schedule_occurrences (
                id TEXT PRIMARY KEY, task_id TEXT NOT NULL, scheduled_for INTEGER NOT NULL, status TEXT NOT NULL,
                terminal INTEGER NOT NULL, next_attempt INTEGER NULL, json TEXT NOT NULL,
                UNIQUE (task_id, scheduled_for));
            CREATE INDEX IF NOT EXISTS schedule_occurrences_task ON schedule_occurrences (task_id, scheduled_for DESC);
            CREATE INDEX IF NOT EXISTS schedule_occurrences_open ON schedule_occurrences (terminal, status);
            CREATE TABLE IF NOT EXISTS schedule_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """);
    }

    private static long Ms(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    private static object Nullable(DateTimeOffset? value) => value is null ? DBNull.Value : Ms(value.Value);

    private static ScheduledTask ReadTask(SqliteDataReader reader) =>
        JsonSerializer.Deserialize<ScheduledTask>(reader.GetString(0), Json)!;

    private static ScheduledOccurrence ReadOccurrence(SqliteDataReader reader) =>
        JsonSerializer.Deserialize<ScheduledOccurrence>(reader.GetString(0), Json)!;

    public ScheduledTask? Get(string id) => QueryTasks("SELECT json FROM schedules WHERE id = $id", c => c.Parameters.AddWithValue("$id", id)).FirstOrDefault();

    public ScheduledTask? GetByRef(int reference) =>
        QueryTasks("SELECT json FROM schedules WHERE ref = $ref", c => c.Parameters.AddWithValue("$ref", reference)).FirstOrDefault();

    public IReadOnlyList<ScheduledTask> List(bool includeFinished, int limit = 200) =>
        QueryTasks(
            includeFinished
                ? "SELECT json FROM schedules ORDER BY ref LIMIT $limit"
                : "SELECT json FROM schedules WHERE status IN ('Active','Paused') ORDER BY ref LIMIT $limit",
            c => c.Parameters.AddWithValue("$limit", limit));

    public int NextRef()
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(ref), 0) + 1 FROM schedules";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public bool Insert(ScheduledTask task)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO schedules (id, ref, version, status, next_utc, json) VALUES ($id, $ref, $version, $status, $next, $json)";
        Bind(command, task);
        return command.ExecuteNonQuery() == 1;
    }

    public bool Update(ScheduledTask task, int expectedVersion)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE schedules SET version = $version, status = $status, next_utc = $next, json = $json WHERE id = $id AND version = $expected";
        Bind(command, task);
        command.Parameters.AddWithValue("$expected", expectedVersion);
        return command.ExecuteNonQuery() == 1;
    }

    public ClaimResult Claim(ScheduledTask updated, int expectedVersion, ScheduledOccurrence occurrence)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE schedules SET version = $version, status = $status, next_utc = $next, json = $json WHERE id = $id AND version = $expected";
            Bind(update, updated);
            update.Parameters.AddWithValue("$expected", expectedVersion);
            if (update.ExecuteNonQuery() != 1)
            {
                transaction.Rollback();
                return ClaimResult.StaleVersion;
            }
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = OccurrenceInsert("INSERT OR IGNORE");
            BindOccurrence(insert, occurrence);
            if (insert.ExecuteNonQuery() != 1)
            {
                transaction.Rollback();
                return ClaimResult.Duplicate;
            }
        }

        transaction.Commit();
        return ClaimResult.Claimed;
    }

    public bool TryAddOccurrence(ScheduledOccurrence occurrence)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = OccurrenceInsert("INSERT OR IGNORE");
        BindOccurrence(command, occurrence);
        return command.ExecuteNonQuery() == 1;
    }

    public void SaveOccurrence(ScheduledOccurrence occurrence)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE schedule_occurrences SET status = $status, terminal = $terminal, next_attempt = $next, json = $json WHERE id = $id";
        BindOccurrence(command, occurrence);
        command.ExecuteNonQuery();
    }

    public ScheduledOccurrence? GetOccurrence(string id) =>
        QueryOccurrences("SELECT json FROM schedule_occurrences WHERE id = $id", c => c.Parameters.AddWithValue("$id", id)).FirstOrDefault();

    public IReadOnlyList<ScheduledOccurrence> OccurrencesOf(string taskId, int limit = 20) =>
        QueryOccurrences(
            "SELECT json FROM schedule_occurrences WHERE task_id = $task ORDER BY scheduled_for DESC LIMIT $limit",
            c =>
            {
                c.Parameters.AddWithValue("$task", taskId);
                c.Parameters.AddWithValue("$limit", limit);
            });

    public IReadOnlyList<ScheduledOccurrence> Open() =>
        QueryOccurrences("SELECT json FROM schedule_occurrences WHERE terminal = 0 ORDER BY scheduled_for LIMIT 500", _ => { });

    public IReadOnlyList<ScheduledTask> Due(DateTimeOffset nowUtc, int limit = 50) =>
        QueryTasks(
            "SELECT json FROM schedules WHERE status = 'Active' AND next_utc IS NOT NULL AND next_utc <= $now ORDER BY next_utc LIMIT $limit",
            c =>
            {
                c.Parameters.AddWithValue("$now", Ms(nowUtc));
                c.Parameters.AddWithValue("$limit", limit);
            });

    public DateTimeOffset? NextWake()
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT MIN(t) FROM (
                SELECT MIN(next_utc) AS t FROM schedules WHERE status = 'Active' AND next_utc IS NOT NULL
                UNION ALL
                SELECT MIN(next_attempt) AS t FROM schedule_occurrences WHERE status = 'RetryWait' AND next_attempt IS NOT NULL)
            """;
        return command.ExecuteScalar() is long value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
    }

    public bool Delete(string taskId)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        using var occurrences = connection.CreateCommand();
        occurrences.Transaction = transaction;
        occurrences.CommandText = "DELETE FROM schedule_occurrences WHERE task_id = $id";
        occurrences.Parameters.AddWithValue("$id", taskId);
        occurrences.ExecuteNonQuery();
        using var task = connection.CreateCommand();
        task.Transaction = transaction;
        task.CommandText = "DELETE FROM schedules WHERE id = $id";
        task.Parameters.AddWithValue("$id", taskId);
        var removed = task.ExecuteNonQuery() == 1;
        transaction.Commit();
        return removed;
    }

    public string? GetSetting(string key)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM schedule_settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string value)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO schedule_settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private static string OccurrenceInsert(string verb) =>
        verb + " INTO schedule_occurrences (id, task_id, scheduled_for, status, terminal, next_attempt, json) VALUES ($id, $task, $for, $status, $terminal, $next, $json)";

    private static void Bind(SqliteCommand command, ScheduledTask task)
    {
        command.Parameters.AddWithValue("$id", task.Id);
        command.Parameters.AddWithValue("$ref", task.Ref);
        command.Parameters.AddWithValue("$version", task.Version);
        command.Parameters.AddWithValue("$status", task.Status.ToString());
        command.Parameters.AddWithValue("$next", Nullable(task.NextOccurrenceUtc));
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(task, Json));
    }

    private static void BindOccurrence(SqliteCommand command, ScheduledOccurrence occurrence)
    {
        command.Parameters.AddWithValue("$id", occurrence.Id);
        command.Parameters.AddWithValue("$task", occurrence.TaskId);
        command.Parameters.AddWithValue("$for", Ms(occurrence.ScheduledForUtc));
        command.Parameters.AddWithValue("$status", occurrence.Status.ToString());
        command.Parameters.AddWithValue("$terminal", occurrence.IsTerminal ? 1 : 0);
        command.Parameters.AddWithValue("$next", Nullable(occurrence.NextAttemptUtc));
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(occurrence, Json));
    }

    private IReadOnlyList<ScheduledTask> QueryTasks(string sql, Action<SqliteCommand> bind)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command);
        using var reader = command.ExecuteReader();
        var list = new List<ScheduledTask>();
        while (reader.Read())
        {
            list.Add(ReadTask(reader));
        }

        return list;
    }

    private IReadOnlyList<ScheduledOccurrence> QueryOccurrences(string sql, Action<SqliteCommand> bind)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command);
        using var reader = command.ExecuteReader();
        var list = new List<ScheduledOccurrence>();
        while (reader.Read())
        {
            list.Add(ReadOccurrence(reader));
        }

        return list;
    }
}