using Jarvis.Infrastructure.Runtime;
using Microsoft.Data.Sqlite;

namespace Jarvis.Infrastructure.Telegram;

public enum ApprovalState
{
    Pending,
    Approved,
    Denied,
    Expired,
}

public enum DecisionOutcome
{
    /// <summary>This call changed Pending to Approved or Denied. It happens at most once per approval.</summary>
    Applied,
    NotPending,
    Expired,
    NotFound,
    WrongOwner,
}

public sealed record PendingApproval(
    string Id, long OwnerId, string Tool, string Arguments, string Fingerprint, string Summary,
    long CreatedAt, long ExpiresAt, ApprovalState State, long? DecidedAt, long? DecidedBy);

/// <summary>
/// Durable remote approvals in the local SQLite file. One row is one request for one exact call (tool, canonical arguments,
/// fingerprint). Pending becomes Approved, Denied or Expired exactly once through a conditional UPDATE, so a double click, a replay
/// or a race can never decide it twice. No secrets, prompts or conversations are stored.
/// </summary>
public sealed class PendingApprovalStore(SqliteDatabase database)
{
    private const string Columns = "id, owner_id, tool, arguments, fingerprint, summary, created_at, expires_at, state, decided_at, decided_by";

    public PendingApproval Create(string id, long ownerId, string tool, string arguments, string fingerprint, string summary, long now, TimeSpan lifetime)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO pending_approvals ({Columns}) VALUES (@id, @owner, @tool, @args, @fp, @summary, @now, @exp, 'Pending', NULL, NULL)";
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@owner", ownerId);
        command.Parameters.AddWithValue("@tool", tool);
        command.Parameters.AddWithValue("@args", arguments);
        command.Parameters.AddWithValue("@fp", fingerprint);
        command.Parameters.AddWithValue("@summary", summary);
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@exp", now + (long)lifetime.TotalMilliseconds);
        command.ExecuteNonQuery();
        return Get(id)!;
    }

    public PendingApproval? Get(string id)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM pending_approvals WHERE id = @id";
        command.Parameters.AddWithValue("@id", id);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new PendingApproval(
                reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetInt64(6), reader.GetInt64(7), Enum.Parse<ApprovalState>(reader.GetString(8)),
                reader.IsDBNull(9) ? null : reader.GetInt64(9), reader.IsDBNull(10) ? null : reader.GetInt64(10))
            : null;
    }

    /// <summary>Records the owner's decision once. Only a still-valid Pending row owned by <paramref name="userId"/> can change.</summary>
    public DecisionOutcome TryDecide(string id, long userId, bool approve, long now)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE pending_approvals SET state = @state, decided_at = @now, decided_by = @user WHERE id = @id AND state = 'Pending' AND owner_id = @user AND expires_at > @now";
        command.Parameters.AddWithValue("@state", approve ? "Approved" : "Denied");
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@user", userId);
        command.Parameters.AddWithValue("@id", id);
        if (command.ExecuteNonQuery() == 1)
        {
            return DecisionOutcome.Applied;
        }

        var row = Get(id);
        if (row is null)
        {
            return DecisionOutcome.NotFound;
        }

        if (row.OwnerId != userId)
        {
            return DecisionOutcome.WrongOwner;
        }

        return row.State == ApprovalState.Pending && TryExpire(id, now) ? DecisionOutcome.Expired : DecisionOutcome.NotPending;
    }

    /// <summary>Marks a still-Pending row whose time is up as Expired. True if it is now (or was just) expired by this call.</summary>
    public bool TryExpire(string id, long now)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE pending_approvals SET state = 'Expired', decided_at = @now WHERE id = @id AND state = 'Pending' AND expires_at <= @now";
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@id", id);
        return command.ExecuteNonQuery() == 1;
    }
}
