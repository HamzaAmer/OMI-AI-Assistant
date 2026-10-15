namespace Jarvis.Scheduling;

public enum ClaimResult
{
    Claimed,

    /// <summary>The task changed since it was read (another writer won): nothing was written.</summary>
    StaleVersion,

    /// <summary>That occurrence already exists: nothing was written.</summary>
    Duplicate,
}

/// <summary>
/// Durable storage of schedules and occurrences. Every method is atomic. <see cref="Claim"/> is the one place an occurrence is
/// created: the new occurrence and the task's advanced next time are written in a single transaction, guarded by the task's version
/// and by uniqueness of (task, scheduled instant), so two scans can never create the same occurrence twice.
/// </summary>
public interface IScheduleStore
{
    ScheduledTask? Get(string id);

    ScheduledTask? GetByRef(int reference);

    IReadOnlyList<ScheduledTask> List(bool includeFinished, int limit = 200);

    int NextRef();

    bool Insert(ScheduledTask task);

    /// <summary>Writes the task if (and only if) the stored version is <paramref name="expectedVersion"/>.</summary>
    bool Update(ScheduledTask task, int expectedVersion);

    ClaimResult Claim(ScheduledTask updated, int expectedVersion, ScheduledOccurrence occurrence);

    /// <summary>Inserts the occurrence unless (task, instant) exists; returns false if it did.</summary>
    bool TryAddOccurrence(ScheduledOccurrence occurrence);

    void SaveOccurrence(ScheduledOccurrence occurrence);

    ScheduledOccurrence? GetOccurrence(string id);

    IReadOnlyList<ScheduledOccurrence> OccurrencesOf(string taskId, int limit = 20);

    /// <summary>Occurrences that are not in a terminal state.</summary>
    IReadOnlyList<ScheduledOccurrence> Open();

    /// <summary>Active tasks whose next occurrence is at or before <paramref name="nowUtc"/>, oldest first.</summary>
    IReadOnlyList<ScheduledTask> Due(DateTimeOffset nowUtc, int limit = 50);

    /// <summary>The earliest instant something needs attention: a task's next time or a retry.</summary>
    DateTimeOffset? NextWake();

    bool Delete(string taskId);

    string? GetSetting(string key);

    void SetSetting(string key, string value);
}