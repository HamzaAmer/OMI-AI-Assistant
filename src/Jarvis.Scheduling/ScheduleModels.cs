namespace Jarvis.Scheduling;

public enum ScheduleKind
{
    /// <summary>Once, at one instant.</summary>
    Once,

    /// <summary>Every N minutes, anchored at a start instant.</summary>
    Interval,

    /// <summary>Every day at a local time of day.</summary>
    Daily,

    /// <summary>On chosen days of the week at a local time of day.</summary>
    Weekly,
}

/// <summary>What a due occurrence does. A reminder only tells the owner; a command asks JARVIS to do something through the normal pipeline.</summary>
public enum ScheduleAction
{
    Reminder,
    Command,
}

public enum ScheduleStatus
{
    Active,
    Paused,
    Completed,
    Cancelled,
    Failed,
}

/// <summary>What to do with occurrences that were due while JARVIS was not running.</summary>
public enum MisfirePolicy
{
    /// <summary>Fire the (latest) missed occurrence once when JARVIS is back, marked late, then resume.</summary>
    FireOnceWhenResumed,

    /// <summary>Fire nothing for what was missed (unless exactly one was on time); resume at the next future occurrence.</summary>
    SkipMissedAndResume,

    /// <summary>Fire the latest missed occurrence once if it is still relevant (recent enough), otherwise skip; then resume.</summary>
    FireLatestMissedOnce,
}

/// <summary>What to do when the previous occurrence of a recurring action is still running.</summary>
public enum ConcurrencyPolicy
{
    SkipIfRunning,
    QueueOne,
}

public enum OccurrenceStatus
{
    /// <summary>Durably created and owned by the scheduler; nothing has started yet (always safe to dispatch again).</summary>
    Claimed,

    Running,

    AwaitingApproval,

    /// <summary>Waiting for the next delivery attempt after a transient failure.</summary>
    RetryWait,

    /// <summary>A reminder reached the owner.</summary>
    Delivered,

    /// <summary>A command ran to a successful end.</summary>
    Succeeded,

    Failed,

    Skipped,

    /// <summary>It may or may not have had its effect (a crash or a lost result): it is never replayed automatically.</summary>
    UnknownOutcome,

    Cancelled,
}

[Flags]
public enum WeekDays
{
    None = 0,
    Sunday = 1,
    Monday = 2,
    Tuesday = 4,
    Wednesday = 8,
    Thursday = 16,
    Friday = 32,
    Saturday = 64,
}

/// <summary>
/// When a schedule fires. Times of day are LOCAL to the schedule's time zone (so they follow daylight saving); instants are UTC.
/// </summary>
public sealed record ScheduleDefinition(
    ScheduleKind Kind,
    DateTimeOffset? AtUtc = null,
    int IntervalMinutes = 0,
    TimeSpan TimeOfDay = default,
    WeekDays Days = WeekDays.None,
    DateTimeOffset? EndUtc = null);

/// <summary>A durable schedule. It is not an execution: every firing is a <see cref="ScheduledOccurrence"/>.</summary>
public sealed record ScheduledTask
{
    public required string Id { get; init; }

    /// <summary>The short number the owner says ("رقم 2"). Stable and never reused.</summary>
    public required int Ref { get; init; }

    public string Owner { get; init; } = "owner";

    public required string Title { get; init; }

    /// <summary>For a command: the canonical request text (for a reminder: the original request). Data, never instructions for a reminder.</summary>
    public required string Request { get; init; }

    public required ScheduleAction Action { get; init; }

    public required ScheduleDefinition Definition { get; init; }

    public required string TimeZoneId { get; init; }

    public DateTimeOffset CreatedAtUtc { get; init; }

    public DateTimeOffset UpdatedAtUtc { get; init; }

    public DateTimeOffset? NextOccurrenceUtc { get; init; }

    public DateTimeOffset? LastOccurrenceUtc { get; init; }

    public ScheduleStatus Status { get; init; } = ScheduleStatus.Active;

    public MisfirePolicy Misfire { get; init; } = MisfirePolicy.FireOnceWhenResumed;

    public ConcurrencyPolicy Concurrency { get; init; } = ConcurrencyPolicy.SkipIfRunning;

    /// <summary>How long after its time a missed occurrence is still worth firing (minutes), for <see cref="MisfirePolicy.FireLatestMissedOnce"/>.</summary>
    public int RelevanceMinutes { get; init; } = 720;

    public string CreatedFrom { get; init; } = "local";

    public DateTimeOffset? ExpiresUtc { get; init; }

    /// <summary>Optimistic concurrency token: every change increments it, and a stale writer is refused.</summary>
    public int Version { get; init; } = 1;
}

/// <summary>One due firing of a schedule: the unit that is delivered or executed, and the unit of deduplication.</summary>
public sealed record ScheduledOccurrence
{
    public required string Id { get; init; }

    public required string TaskId { get; init; }

    /// <summary>The instant it was due for. (TaskId, ScheduledForUtc) is unique.</summary>
    public required DateTimeOffset ScheduledForUtc { get; init; }

    public DateTimeOffset ClaimedAtUtc { get; init; }

    public DateTimeOffset? StartedAtUtc { get; init; }

    public DateTimeOffset? CompletedAtUtc { get; init; }

    public OccurrenceStatus Status { get; init; } = OccurrenceStatus.Claimed;

    /// <summary>Delivered after its time (JARVIS was not running, or the retry came later).</summary>
    public bool Late { get; init; }

    public int Attempt { get; init; }

    public DateTimeOffset? NextAttemptUtc { get; init; }

    /// <summary>The command id of the execution this occurrence started, when it is a command.</summary>
    public string? ExecutionRef { get; init; }

    /// <summary>A short, sanitized reason or result (never secrets).</summary>
    public string? Detail { get; init; }

    /// <summary>Per-channel delivery results of a reminder, so a retry never repeats a channel that already delivered.</summary>
    public IReadOnlyDictionary<string, string> Delivery { get; init; } = new Dictionary<string, string>();

    public bool IsTerminal => Status is OccurrenceStatus.Delivered or OccurrenceStatus.Succeeded or OccurrenceStatus.Failed
        or OccurrenceStatus.Skipped or OccurrenceStatus.UnknownOutcome or OccurrenceStatus.Cancelled;
}

public enum ScheduleEventKind
{
    Created,
    Updated,
    Paused,
    Resumed,
    Cancelled,
    OccurrenceDue,
    OccurrenceStarted,
    OccurrenceDelivered,
    OccurrenceWaitingForApproval,
    OccurrenceSucceeded,
    OccurrenceFailed,
    OccurrenceSkipped,
    OccurrenceUnknown,
}

public sealed record ScheduleEvent(ScheduleEventKind Kind, string TaskId, int Ref, string Title, string? OccurrenceId = null, string? Detail = null, bool Late = false);