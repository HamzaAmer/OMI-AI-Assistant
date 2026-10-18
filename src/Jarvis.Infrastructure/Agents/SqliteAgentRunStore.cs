using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Jarvis.Agents;
using Jarvis.Infrastructure.Runtime;
using Microsoft.Data.Sqlite;

namespace Jarvis.Infrastructure.Agents;

/// <summary>
/// Durable agent runs in the runtime's SQLite database. A run is one row (its fields as JSON, with the columns that are queried kept
/// beside it) and its steps are rows of their own; a write replaces both in one transaction and is compare-and-set on the run's version.
/// Reads are bounded and indexed by status and time. Nothing here stores a prompt or a raw provider answer: only the compact fields the
/// runtime itself keeps.
/// </summary>
public sealed class SqliteAgentRunStore : IAgentRunStore
{
    private const int MaxEventsPerRun = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly SqliteDatabase _database;

    public SqliteAgentRunStore(SqliteDatabase database)
    {
        _database = database;
        using var connection = _database.Open();
        SqliteDatabase.Execute(connection, """
            CREATE TABLE IF NOT EXISTS agent_runs (
                id TEXT PRIMARY KEY, ref INTEGER NOT NULL UNIQUE, idempotency_key TEXT NULL UNIQUE, status TEXT NOT NULL,
                updated_at INTEGER NOT NULL, version INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS agent_runs_status ON agent_runs (status, updated_at);
            CREATE TABLE IF NOT EXISTS agent_steps (
                id TEXT PRIMARY KEY, run_id TEXT NOT NULL, seq INTEGER NOT NULL, status TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS agent_steps_run ON agent_steps (run_id, seq);
            CREATE TABLE IF NOT EXISTS agent_events (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT NOT NULL, step_id TEXT NULL, at INTEGER NOT NULL, kind TEXT NOT NULL, data TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS agent_events_run ON agent_events (run_id, seq);
            CREATE TABLE IF NOT EXISTS agent_counters (name TEXT PRIMARY KEY, value INTEGER NOT NULL);
            """);
    }

    public AgentRun? Get(string id) => One("SELECT json FROM agent_runs WHERE id = $v", id);

    public AgentRun? ByRef(int reference) => One("SELECT json FROM agent_runs WHERE ref = $v", reference);

    public AgentRun? FindByKey(string idempotencyKey) => One("SELECT json FROM agent_runs WHERE idempotency_key = $v", idempotencyKey);

    public IReadOnlyList<AgentRun> List(bool activeOnly, int limit = 50)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM agent_runs " +
            (activeOnly ? "WHERE status NOT IN ('Completed', 'Failed', 'Cancelled') " : string.Empty) +
            "ORDER BY updated_at DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        var runs = new List<AgentRun>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                runs.Add(Read(reader.GetString(0)));
            }
        }

        foreach (var run in runs)
        {
            run.Steps = LoadSteps(connection, run.Id);
        }

        return runs;
    }

    public int NextRef()
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO agent_counters (name, value) VALUES ('run', 1) ON CONFLICT(name) DO UPDATE SET value = value + 1 RETURNING value";
        var next = Convert.ToInt32(command.ExecuteScalar());
        transaction.Commit();
        return next;
    }

    public bool Insert(AgentRun run)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO agent_runs (id, ref, idempotency_key, status, updated_at, version, json)
                VALUES ($id, $ref, $key, $status, $at, $version, $json)
                """;
            Bind(command, run);
            command.ExecuteNonQuery();
            WriteSteps(connection, transaction, run);
            transaction.Commit();
            return true;
        }
        catch (SqliteException failure) when (failure.SqliteErrorCode == 19)
        {
            return false;
        }
    }

    public bool Update(AgentRun run, int expectedVersion)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        var previous = run.Version;
        run.Version = expectedVersion + 1;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE agent_runs SET status = $status, updated_at = $at, version = $version, json = $json
            WHERE id = $id AND version = $expected
            """;
        Bind(command, run);
        command.Parameters.AddWithValue("$expected", expectedVersion);
        if (command.ExecuteNonQuery() == 0)
        {
            run.Version = previous;
            return false;
        }

        WriteSteps(connection, transaction, run);
        transaction.Commit();
        return true;
    }

    public void AddEvent(string runId, string? stepId, DateTimeOffset timeUtc, AgentEventKind kind, string data)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agent_events (run_id, step_id, at, kind, data) VALUES ($run, $step, $at, $kind, $data);
            DELETE FROM agent_events WHERE run_id = $run AND seq <= (SELECT MAX(seq) FROM agent_events WHERE run_id = $run) - $keep;
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$step", (object?)stepId ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", timeUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$kind", kind.ToString());
        command.Parameters.AddWithValue("$data", data);
        command.Parameters.AddWithValue("$keep", MaxEventsPerRun);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<AgentEvent> Events(string runId, int limit = 50)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT seq, step_id, at, kind, data FROM agent_events WHERE run_id = $run ORDER BY seq DESC LIMIT $limit";
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, MaxEventsPerRun));
        var events = new List<AgentEvent>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            events.Add(new AgentEvent(
                reader.GetInt64(0), runId, reader.IsDBNull(1) ? null : reader.GetString(1), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                Enum.TryParse<AgentEventKind>(reader.GetString(3), out var kind) ? kind : AgentEventKind.Recovered, reader.GetString(4)));
        }

        events.Reverse();
        return events;
    }

    private AgentRun? One(string sql, object value)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$v", value);
        if (command.ExecuteScalar() is not string json)
        {
            return null;
        }

        var run = Read(json);
        run.Steps = LoadSteps(connection, run.Id);
        return run;
    }

    private static AgentRun Read(string json) => JsonSerializer.Deserialize<AgentRun>(json, Json)!;

    private static List<AgentStep> LoadSteps(SqliteConnection connection, string runId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM agent_steps WHERE run_id = $run ORDER BY seq LIMIT 64";
        command.Parameters.AddWithValue("$run", runId);
        var steps = new List<AgentStep>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            steps.Add(JsonSerializer.Deserialize<AgentStep>(reader.GetString(0), Json)!);
        }

        return steps;
    }

    private static void Bind(SqliteCommand command, AgentRun run)
    {
        var node = JsonSerializer.SerializeToNode(run, Json)!.AsObject();
        node.Remove("steps");
        command.Parameters.AddWithValue("$id", run.Id);
        command.Parameters.AddWithValue("$ref", run.Ref);
        command.Parameters.AddWithValue("$key", (object?)run.IdempotencyKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", run.Status.ToString());
        command.Parameters.AddWithValue("$at", run.UpdatedUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$version", run.Version);
        command.Parameters.AddWithValue("$json", node.ToJsonString());
    }

    private static void WriteSteps(SqliteConnection connection, SqliteTransaction transaction, AgentRun run)
    {
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM agent_steps WHERE run_id = $run";
            delete.Parameters.AddWithValue("$run", run.Id);
            delete.ExecuteNonQuery();
        }

        foreach (var step in run.Steps)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO agent_steps (id, run_id, seq, status, json) VALUES ($id, $run, $seq, $status, $json)";
            insert.Parameters.AddWithValue("$id", step.Id);
            insert.Parameters.AddWithValue("$run", run.Id);
            insert.Parameters.AddWithValue("$seq", step.Sequence);
            insert.Parameters.AddWithValue("$status", step.Status.ToString());
            insert.Parameters.AddWithValue("$json", JsonSerializer.Serialize(step, Json));
            insert.ExecuteNonQuery();
        }
    }
}
