using System.Security.Cryptography;
using System.Text;
using Omi.Infrastructure.Runtime;
using Omi.Memory;
using Microsoft.Data.Sqlite;

namespace Omi.Infrastructure.Memory;

/// <summary>
/// Windows DPAPI (current user) protection for memory values at rest. No custom cryptography: the key belongs to the Windows profile,
/// so a copied database file is unreadable elsewhere. Moving to another machine goes through the owner's explicit export.
/// </summary>
public sealed class DpapiValueProtector : IValueProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("OMI.PersonalMemory.v1");

    // Values written before the product was renamed were protected under its old name. They are still read; new writes use the new one.
    private static readonly byte[] LegacyEntropy = Encoding.UTF8.GetBytes("JARVIS.PersonalMemory.v1");

    public byte[] Protect(string plain) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);

    public string Unprotect(byte[] protectedValue)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedValue, Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedValue, LegacyEntropy, DataProtectionScope.CurrentUser));
        }
    }
}

/// <summary>
/// The durable Personal Memory store, in the same local SQLite file as the rest of the runtime. One owner profile has one store, so
/// every transport shares it. Values are encrypted per row; category, key, version, source and timestamps stay readable so the store
/// can be indexed and audited without exposing what the owner said. All mutations are single transactions.
/// </summary>
public sealed class SqliteMemoryStore : IMemoryStore
{
    public const int SchemaVersion = 1;

    private readonly SqliteDatabase _database;
    private readonly IValueProtector _protector;

    public SqliteMemoryStore(SqliteDatabase database, IValueProtector? protector = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _protector = protector ?? new DpapiValueProtector();
        using var connection = _database.Open();
        SqliteDatabase.Execute(connection, """
            CREATE TABLE IF NOT EXISTS memory_meta (name TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS memory_items (
                id TEXT PRIMARY KEY, category TEXT NOT NULL, key TEXT NOT NULL, value_enc BLOB NOT NULL,
                status TEXT NOT NULL, version INTEGER NOT NULL, importance INTEGER NOT NULL, source TEXT NOT NULL,
                created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL, last_used_at INTEGER NULL, expires_at INTEGER NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS memory_active_key ON memory_items (category, key) WHERE status = 'active';
            CREATE TABLE IF NOT EXISTS memory_events (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, at INTEGER NOT NULL, action TEXT NOT NULL, category TEXT NOT NULL,
                key TEXT NOT NULL, memory_id TEXT NOT NULL, version INTEGER NOT NULL, source TEXT NOT NULL);
            INSERT OR IGNORE INTO memory_meta (name, value) VALUES ('schema_version', '1');
            """);
    }

    public IReadOnlyList<MemoryRecord> ActiveRecords()
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, category, key, value_enc, source, created_at, updated_at, last_used_at, expires_at, importance, version FROM memory_items WHERE status = 'active'";
        var result = new List<MemoryRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(Read(reader));
        }

        return result;
    }

    public MemoryStoreWrite Upsert(MemoryCategory category, string key, string value, string source, MemoryImportance importance, DateTimeOffset now, DateTimeOffset? expiresAt) =>
        UpsertMany([new MemoryUpsert(category, key, value, importance, expiresAt)], source, now)[0];

    public IReadOnlyList<MemoryStoreWrite> UpsertMany(IReadOnlyList<MemoryUpsert> items, string source, DateTimeOffset now)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        var writes = new List<MemoryStoreWrite>(items.Count);
        try
        {
            foreach (var item in items)
            {
                writes.Add(UpsertCore(connection, transaction, item, source, now));
            }

            transaction.Commit();
        }
        catch
        {
            // All or none: nothing of a failed batch stays.
            transaction.Rollback();
            throw;
        }

        return writes;
    }

    private MemoryStoreWrite UpsertCore(SqliteConnection connection, SqliteTransaction transaction, MemoryUpsert item, string source, DateTimeOffset now)
    {
        var (category, key, value, importance, expiresAt) = (item.Category, item.Key, item.Value, item.Importance, item.ExpiresAt);
        MemoryRecord? existing;
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id, category, key, value_enc, source, created_at, updated_at, last_used_at, expires_at, importance, version FROM memory_items WHERE status = 'active' AND category = $c AND key = $k";
            select.Parameters.AddWithValue("$c", category.ToString());
            select.Parameters.AddWithValue("$k", key);
            using var reader = select.ExecuteReader();
            existing = reader.Read() ? Read(reader) : null;
        }

        var stamp = now.ToUnixTimeMilliseconds();
        if (existing is not null && string.Equals(existing.Value, value, StringComparison.Ordinal))
        {
            if (existing.Importance == importance && existing.ExpiresAt == expiresAt)
            {
                return new MemoryStoreWrite(MemoryOutcome.Unchanged, existing, null);
            }

            using var touch = connection.CreateCommand();
            touch.Transaction = transaction;
            touch.CommandText = "UPDATE memory_items SET importance = $i, expires_at = $e, updated_at = $u WHERE id = $id";
            touch.Parameters.AddWithValue("$i", (int)importance);
            touch.Parameters.AddWithValue("$e", expiresAt is null ? DBNull.Value : expiresAt.Value.ToUnixTimeMilliseconds());
            touch.Parameters.AddWithValue("$u", stamp);
            touch.Parameters.AddWithValue("$id", existing.Id);
            touch.ExecuteNonQuery();
            return new MemoryStoreWrite(MemoryOutcome.Unchanged, existing with { Importance = importance, ExpiresAt = expiresAt, UpdatedAt = now }, null);
        }

        var id = Guid.NewGuid().ToString("N");
        var version = 1;
        var created = stamp;
        var outcome = MemoryOutcome.Created;
        if (existing is not null)
        {
            // One active truth: the old row is superseded and its value erased; the audit trail keeps what happened, not what was said.
            using var supersede = connection.CreateCommand();
            supersede.Transaction = transaction;
            supersede.CommandText = "UPDATE memory_items SET status = 'superseded', value_enc = x'', updated_at = $u WHERE id = $id";
            supersede.Parameters.AddWithValue("$u", stamp);
            supersede.Parameters.AddWithValue("$id", existing.Id);
            supersede.ExecuteNonQuery();
            version = existing.Version + 1;
            created = existing.CreatedAt.ToUnixTimeMilliseconds();
            outcome = MemoryOutcome.Updated;
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO memory_items (id, category, key, value_enc, status, version, importance, source, created_at, updated_at, last_used_at, expires_at) VALUES ($id, $c, $k, $v, 'active', $ver, $i, $s, $cr, $u, NULL, $e)";
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$c", category.ToString());
            insert.Parameters.AddWithValue("$k", key);
            insert.Parameters.AddWithValue("$v", _protector.Protect(value));
            insert.Parameters.AddWithValue("$ver", version);
            insert.Parameters.AddWithValue("$i", (int)importance);
            insert.Parameters.AddWithValue("$s", source);
            insert.Parameters.AddWithValue("$cr", created);
            insert.Parameters.AddWithValue("$u", stamp);
            insert.Parameters.AddWithValue("$e", expiresAt is null ? DBNull.Value : expiresAt.Value.ToUnixTimeMilliseconds());
            insert.ExecuteNonQuery();
        }

        AddEvent(connection, transaction, stamp, outcome == MemoryOutcome.Created ? "create" : "update", category, key, id, version, source);
        var record = new MemoryRecord(id, category, key, value, source, DateTimeOffset.FromUnixTimeMilliseconds(created), now, null, expiresAt, importance, version);
        return new MemoryStoreWrite(outcome, record, existing?.Value);
    }

    public int Forget(IReadOnlyCollection<string> ids, string source, DateTimeOffset now)
    {
        if (ids.Count == 0)
        {
            return 0;
        }

        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        var removed = 0;
        foreach (var id in ids)
        {
            string? category = null;
            string? key = null;
            var version = 0;
            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT category, key, version FROM memory_items WHERE id = $id AND status = 'active'";
                select.Parameters.AddWithValue("$id", id);
                using var reader = select.ExecuteReader();
                if (reader.Read())
                {
                    (category, key, version) = (reader.GetString(0), reader.GetString(1), reader.GetInt32(2));
                }
            }

            if (category is null || key is null)
            {
                continue;
            }

            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE memory_items SET status = 'forgotten', value_enc = x'', updated_at = $u WHERE id = $id";
            update.Parameters.AddWithValue("$u", now.ToUnixTimeMilliseconds());
            update.Parameters.AddWithValue("$id", id);
            removed += update.ExecuteNonQuery();
            AddEvent(connection, transaction, now.ToUnixTimeMilliseconds(), "forget", Enum.Parse<MemoryCategory>(category), key, id, version, source);
        }

        transaction.Commit();
        return removed;
    }

    public void Touch(IReadOnlyCollection<string> ids, DateTimeOffset now)
    {
        if (ids.Count == 0)
        {
            return;
        }

        try
        {
            using var connection = _database.Open();
            using var transaction = connection.BeginTransaction();
            foreach (var id in ids)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE memory_items SET last_used_at = $t WHERE id = $id AND status = 'active'";
                command.Parameters.AddWithValue("$t", now.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        catch (SqliteException)
        {
            // Usage bookkeeping never fails a read.
        }
    }

    public IReadOnlyList<MemoryEvent> Events(int limit)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT at, action, category, key, memory_id, version, source FROM memory_events ORDER BY seq DESC LIMIT $n";
        command.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 500));
        var events = new List<MemoryEvent>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            events.Add(new MemoryEvent(
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
                reader.GetString(1),
                Enum.Parse<MemoryCategory>(reader.GetString(2)),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5),
                reader.GetString(6)));
        }

        return events;
    }

    private MemoryRecord Read(SqliteDataReader reader)
    {
        var bytes = (byte[])reader["value_enc"];
        string value;
        try
        {
            value = bytes.Length == 0 ? string.Empty : _protector.Unprotect(bytes);
        }
        catch (CryptographicException)
        {
            // Written under another Windows profile: unreadable here, never guessed.
            value = string.Empty;
        }

        return new MemoryRecord(
            reader.GetString(0),
            Enum.Parse<MemoryCategory>(reader.GetString(1)),
            reader.GetString(2),
            value,
            reader.GetString(4),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
            reader.IsDBNull(7) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
            reader.IsDBNull(8) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8)),
            (MemoryImportance)reader.GetInt32(9),
            reader.GetInt32(10));
    }

    private static void AddEvent(SqliteConnection connection, SqliteTransaction transaction, long at, string action, MemoryCategory category, string key, string id, int version, string source)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO memory_events (at, action, category, key, memory_id, version, source) VALUES ($a, $act, $c, $k, $id, $v, $s)";
        command.Parameters.AddWithValue("$a", at);
        command.Parameters.AddWithValue("$act", action);
        command.Parameters.AddWithValue("$c", category.ToString());
        command.Parameters.AddWithValue("$k", key);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$v", version);
        command.Parameters.AddWithValue("$s", source);
        command.ExecuteNonQuery();
    }
}
