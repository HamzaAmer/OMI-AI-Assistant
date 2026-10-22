using System.Text.Json;
using System.Text.Json.Serialization;
using Omi.Intelligence;
using Microsoft.Data.Sqlite;

namespace Omi.Infrastructure.Runtime;

/// <summary>
/// SQLite persistence of the personal agent's projects, goals, follow-ups, routines, milestones and suggestions, plus its small
/// key/value context, in the runtime database. Each record is a JSON document with an indexed id, reference, version and status;
/// updates are compare-and-set on the version, reads are bounded.
/// </summary>
public sealed class SqliteAgentStore : IAgentStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly SqliteDatabase _database;

    public SqliteAgentStore(SqliteDatabase database)
    {
        _database = database;
        using var connection = _database.Open();
        foreach (var table in new[] { "agent_projects", "agent_goals", "agent_open_loops", "agent_routines", "agent_milestones", "agent_suggestions" })
        {
            SqliteDatabase.Execute(connection, $"""
                CREATE TABLE IF NOT EXISTS {table} (
                    id TEXT PRIMARY KEY, ref INTEGER NOT NULL UNIQUE, version INTEGER NOT NULL, json TEXT NOT NULL);
                """);
        }

        SqliteDatabase.Execute(connection, "CREATE TABLE IF NOT EXISTS agent_context (key TEXT PRIMARY KEY, value TEXT NOT NULL);");
        Projects = new Collection<Project>(_database, "agent_projects");
        Goals = new Collection<Goal>(_database, "agent_goals");
        Loops = new Collection<OpenLoop>(_database, "agent_open_loops");
        Routines = new Collection<Routine>(_database, "agent_routines");
        Milestones = new Collection<Milestone>(_database, "agent_milestones");
        Suggestions = new Collection<SuggestionRecord>(_database, "agent_suggestions");
    }

    public IAgentCollection<Project> Projects { get; }

    public IAgentCollection<Goal> Goals { get; }

    public IAgentCollection<OpenLoop> Loops { get; }

    public IAgentCollection<Routine> Routines { get; }

    public IAgentCollection<Milestone> Milestones { get; }

    public IAgentCollection<SuggestionRecord> Suggestions { get; }

    public string? GetValue(string key)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM agent_context WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    public void SetValue(string key, string value)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO agent_context (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    public void DeleteValue(string key)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM agent_context WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// One table. Reads of the whole table are kept in memory until the next write through this collection: the context for every
    /// model request reads several tables, and re-opening the database and re-parsing every document each time made that the slow
    /// part of a request. The runtime is the only writer of its profile (one runtime per profile), and the records are immutable, so
    /// the cached list is always what the database holds.
    /// </summary>
    private sealed class Collection<T>(SqliteDatabase database, string table) : IAgentCollection<T> where T : class, IAgentEntity
    {
        private readonly object _gate = new();
        private IReadOnlyList<T>? _all;
        private int _allLimit;
        private long _generation;

        public T? Get(string id) =>
            Cached()?.FirstOrDefault(e => e.Id == id) ?? Query("SELECT json FROM " + table + " WHERE id = $a", c => c.Parameters.AddWithValue("$a", id)).FirstOrDefault();

        public T? ByRef(int reference) =>
            Cached()?.FirstOrDefault(e => e.Ref == reference) ?? Query("SELECT json FROM " + table + " WHERE ref = $a", c => c.Parameters.AddWithValue("$a", reference)).FirstOrDefault();

        public IReadOnlyList<T> All(int limit = 500)
        {
            lock (_gate)
            {
                if (_all is { } cached && _allLimit == limit)
                {
                    return cached;
                }
            }

            long generation;
            lock (_gate)
            {
                generation = _generation;
            }

            var rows = Query("SELECT json FROM " + table + " ORDER BY ref LIMIT $a", c => c.Parameters.AddWithValue("$a", limit));
            lock (_gate)
            {
                // A write that happened while this read ran makes the result possibly old: it is returned but not kept.
                if (generation == _generation)
                {
                    _all = rows;
                    _allLimit = limit;
                }
            }

            return rows;
        }

        private IReadOnlyList<T>? Cached()
        {
            lock (_gate)
            {
                return _all;
            }
        }

        private void Invalidate()
        {
            lock (_gate)
            {
                _all = null;
                _generation++;
            }
        }

        public int NextRef()
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(MAX(ref), 0) + 1 FROM " + table;
            return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        public bool Insert(T entity)
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT OR IGNORE INTO " + table + " (id, ref, version, json) VALUES ($id, $ref, $version, $json)";
            Bind(command, entity);
            var changed = command.ExecuteNonQuery() == 1;
            Invalidate();
            return changed;
        }

        public bool Update(T entity, int expectedVersion)
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE " + table + " SET version = $version, json = $json WHERE id = $id AND version = $expected";
            Bind(command, entity);
            command.Parameters.AddWithValue("$expected", expectedVersion);
            var changed = command.ExecuteNonQuery() == 1;
            Invalidate();
            return changed;
        }

        public bool Delete(string id)
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM " + table + " WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            var changed = command.ExecuteNonQuery() == 1;
            Invalidate();
            return changed;
        }

        private static void Bind(SqliteCommand command, T entity)
        {
            command.Parameters.AddWithValue("$id", entity.Id);
            command.Parameters.AddWithValue("$ref", entity.Ref);
            command.Parameters.AddWithValue("$version", entity.Version);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(entity, Json));
        }

        private List<T> Query(string sql, Action<SqliteCommand> bind)
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            bind(command);
            using var reader = command.ExecuteReader();
            var list = new List<T>();
            while (reader.Read())
            {
                if (JsonSerializer.Deserialize<T>(reader.GetString(0), Json) is { } item)
                {
                    list.Add(item);
                }
            }

            return list;
        }
    }
}