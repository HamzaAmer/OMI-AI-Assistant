using System.Collections.Concurrent;

namespace Jarvis.Scheduling;

/// <summary>What the handler reports back for one occurrence.</summary>
public sealed record OccurrenceOutcome(OccurrenceStatus Status, string? Detail = null)
{
    public static OccurrenceOutcome Delivered(string? detail = null) => new(OccurrenceStatus.Delivered, detail);

    public static OccurrenceOutcome Succeeded(string? detail = null) => new(OccurrenceStatus.Succeeded, detail);

    public static OccurrenceOutcome Failed(string? detail = null) => new(OccurrenceStatus.Failed, detail);

    /// <summary>A transient failure before anything happened: it may be tried again later (bounded, with backoff).</summary>
    public static OccurrenceOutcome Retry(string? detail = null) => new(OccurrenceStatus.RetryWait, detail);

    public static OccurrenceOutcome Unknown(string? detail = null) => new(OccurrenceStatus.UnknownOutcome, detail);

    /// <summary>The command is waiting for the owner (not failed, not finished): the occurrence stays open.</summary>
    public static OccurrenceOutcome Waiting(string? detail = null) => new(OccurrenceStatus.AwaitingApproval, detail);
}

public enum ReconciliationKind
{
    /// <summary>The durable facts show the capability was never invoked: dispatching again is safe.</summary>
    NotInvoked,

    /// <summary>The durable facts decide the result (confirmed success or a known failure): nothing is executed again.</summary>
    Decided,

    /// <summary>The effect may or may not have happened: never replayed.</summary>
    Unknown,
}

/// <summary>What startup recovery learned from the authoritative execution state about an occurrence that was running.</summary>
public sealed record Reconciliation(ReconciliationKind Kind, OccurrenceOutcome? Outcome = null)
{
    public static Reconciliation NotInvoked { get; } = new(ReconciliationKind.NotInvoked);

    public static Reconciliation Unknown { get; } = new(ReconciliationKind.Unknown);

    public static Reconciliation Decided(OccurrenceOutcome outcome) => new(ReconciliationKind.Decided, outcome);
}

/// <summary>Lets the handler report progress that is persisted as it happens.</summary>
public interface IOccurrenceProgress
{
    void Started(string? executionRef);

    void AwaitingApproval();

    void Delivery(string channel, string state);
}

/// <summary>Does the work of a due occurrence: delivers a reminder, or runs a command through the normal pipeline.</summary>
public interface IOccurrenceHandler
{
    Task<OccurrenceOutcome> HandleAsync(ScheduledTask task, ScheduledOccurrence occurrence, IOccurrenceProgress progress, CancellationToken cancellationToken);

    /// <summary>
    /// Startup recovery for a command that was left running: consult the authoritative execution record (not a cached status).
    /// Without a handler that knows, the safe answer is "unknown": it is never replayed.
    /// </summary>
    Task<Reconciliation> ReconcileAsync(ScheduledTask task, ScheduledOccurrence occurrence, CancellationToken cancellationToken) =>
        Task.FromResult(Reconciliation.Unknown);
}

/// <summary>
/// The one scheduler of a runtime. It keeps no schedule in memory only: everything goes through the store. A due task becomes a
/// durable occurrence in one transaction (and its next time advances in the same transaction), so duplicate scans, a crash after the
/// claim, or a restart cannot execute an occurrence twice. Side effects keep the existing execution semantics: this layer never
/// replays an occurrence that may already have started.
/// </summary>
public sealed class SchedulerService : IDisposable
{
    /// <summary>An occurrence at most this late counts as on time (the wake-up and scan latency).</summary>
    public static readonly TimeSpan OnTimeGrace = TimeSpan.FromSeconds(90);

    public const int MaxAttempts = 5;

    private readonly IScheduleStore _store;
    private readonly TimeProvider _time;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<string, Task> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private int _started;

    public SchedulerService(IScheduleStore store, TimeProvider? time = null, Action<string>? log = null)
    {
        _store = store;
        _time = time ?? TimeProvider.System;
        _log = log ?? (_ => { });
    }

    public IOccurrenceHandler? Handler { get; set; }

    public event Action<ScheduleEvent>? Changed;

    public IScheduleStore Store => _store;

    public TimeProvider Clock => _time;

    // ------------------------------------------------------------------ time zone

    public const string TimeZoneSetting = "timezone";

    /// <summary>The schedule time zone: the saved JARVIS setting, else the machine's current zone.</summary>
    public string TimeZoneId => _store.GetSetting(TimeZoneSetting) is { Length: > 0 } saved ? saved : TimeZoneInfo.Local.Id;

    public TimeZoneInfo Zone => Recurrence.ResolveZone(TimeZoneId);

    public bool SetTimeZone(string id)
    {
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception failure) when (failure is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }

        _store.SetSetting(TimeZoneSetting, id);
        return true;
    }

    // ------------------------------------------------------------------ management

    public sealed record CreateRequest(string Title, string Request, ScheduleAction Action, ScheduleSpec Spec, string CreatedFrom = "local", string? TimeZoneId = null);

    /// <summary>Creates a schedule, or returns null when the time cannot be placed in the future.</summary>
    public ScheduledTask? Create(CreateRequest request)
    {
        var zoneId = request.TimeZoneId ?? TimeZoneId;
        var zone = Recurrence.ResolveZone(zoneId);
        var now = _time.GetUtcNow();
        if (ScheduleResolver.Resolve(request.Spec, now, zone) is not { } resolved)
        {
            return null;
        }

        var recurring = resolved.Definition.Kind is not ScheduleKind.Once;
        var task = new ScheduledTask
        {
            Id = Guid.NewGuid().ToString("N"),
            Ref = _store.NextRef(),
            Title = Clip(request.Title, 120),
            Request = Clip(request.Request, 400),
            Action = request.Action,
            Definition = resolved.Definition,
            TimeZoneId = zoneId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            NextOccurrenceUtc = resolved.FirstUtc,
            Misfire = DefaultMisfire(resolved.Definition),
            Concurrency = request.Action == ScheduleAction.Command ? ConcurrencyPolicy.SkipIfRunning : ConcurrencyPolicy.SkipIfRunning,
            CreatedFrom = request.CreatedFrom,
        };
        _ = recurring;
        if (!_store.Insert(task))
        {
            return null;
        }

        _log($"scheduler: created #{task.Ref} {task.Definition.Kind} next {task.NextOccurrenceUtc:u}");
        Raise(ScheduleEventKind.Created, task);
        Wake();
        return task;
    }

    public ScheduledTask? Find(int reference) => _store.GetByRef(reference);

    public IReadOnlyList<ScheduledTask> List(bool includeFinished = false) => _store.List(includeFinished);

    public IReadOnlyList<ScheduledOccurrence> History(string taskId, int limit = 10) => _store.OccurrencesOf(taskId, limit);

    public ScheduledTask? Pause(string id) => Mutate(id, t => t.Status == ScheduleStatus.Active ? t with { Status = ScheduleStatus.Paused } : null, ScheduleEventKind.Paused);

    public ScheduledTask? Resume(string id)
    {
        var now = _time.GetUtcNow();
        return Mutate(id, t =>
        {
            if (t.Status != ScheduleStatus.Paused)
            {
                return null;
            }

            // Nothing is made up for the time it was paused: it resumes at the next future occurrence.
            var next = Recurrence.NextAfter(t.Definition, Recurrence.ResolveZone(t.TimeZoneId), now);
            return t with { Status = next is null ? ScheduleStatus.Completed : ScheduleStatus.Active, NextOccurrenceUtc = next };
        }, ScheduleEventKind.Resumed);
    }

    public ScheduledTask? Cancel(string id)
    {
        var task = Mutate(id, t => t.Status is ScheduleStatus.Active or ScheduleStatus.Paused ? t with { Status = ScheduleStatus.Cancelled, NextOccurrenceUtc = null } : null, ScheduleEventKind.Cancelled);
        if (task is not null)
        {
            // Occurrences that have not started (waiting for a retry, or claimed) never will.
            foreach (var open in _store.Open().Where(o => o.TaskId == id && o.Status is OccurrenceStatus.Claimed or OccurrenceStatus.RetryWait))
            {
                _store.SaveOccurrence(open with { Status = OccurrenceStatus.Cancelled, CompletedAtUtc = _time.GetUtcNow(), Detail = "schedule cancelled" });
            }
        }

        return task;
    }

    /// <summary>Changes when (and optionally what). History is untouched; the next time is recalculated; the engine is woken.</summary>
    public ScheduledTask? Edit(string id, ScheduleSpec? spec = null, string? title = null)
    {
        var now = _time.GetUtcNow();
        ScheduleResolver.Resolved? resolved = null;
        if (spec is not null)
        {
            var current = _store.Get(id);
            if (current is null || ScheduleResolver.Resolve(spec, now, Recurrence.ResolveZone(current.TimeZoneId)) is not { } placed)
            {
                return null;
            }

            resolved = placed;
        }

        return Mutate(id, t =>
        {
            if (t.Status is not (ScheduleStatus.Active or ScheduleStatus.Paused))
            {
                return null;
            }

            var edited = t;
            if (resolved is not null)
            {
                edited = edited with
                {
                    Definition = resolved.Definition,
                    NextOccurrenceUtc = t.Status == ScheduleStatus.Active ? resolved.FirstUtc : null,
                    Misfire = DefaultMisfire(resolved.Definition),
                };
            }

            return title is null ? edited : edited with { Title = Clip(title, 120) };
        }, ScheduleEventKind.Updated);
    }

    /// <summary>Fires the schedule once now, as an extra occurrence. The regular schedule is unchanged.</summary>
    public ScheduledOccurrence? RunNow(string id)
    {
        var task = _store.Get(id);
        if (task is null || task.Status is ScheduleStatus.Cancelled or ScheduleStatus.Failed)
        {
            return null;
        }

        var now = _time.GetUtcNow();
        var occurrence = NewOccurrence(task, TruncateToMilliseconds(now), now, late: false) with { Detail = "run now" };
        if (!_store.TryAddOccurrence(occurrence))
        {
            return null;
        }

        Raise(ScheduleEventKind.OccurrenceDue, task, occurrence);
        Dispatch(task, occurrence);
        return occurrence;
    }

    public bool Delete(string id)
    {
        var task = _store.Get(id);
        return task is not null && task.Status is ScheduleStatus.Completed or ScheduleStatus.Cancelled or ScheduleStatus.Failed && _store.Delete(id);
    }

    private ScheduledTask? Mutate(string id, Func<ScheduledTask, ScheduledTask?> change, ScheduleEventKind kind)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var task = _store.Get(id);
            if (task is null || change(task) is not { } changed)
            {
                return null;
            }

            var updated = changed with { Version = task.Version + 1, UpdatedAtUtc = _time.GetUtcNow() };
            if (_store.Update(updated, task.Version))
            {
                Raise(kind, updated);
                Wake();
                return updated;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ the engine

    /// <summary>Recovers what a restart left, then runs the wait/scan loop in the background.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        Recover();
        _loop = Task.Run(() => RunAsync(_stop.Token));
        _log("scheduler: started");
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
        {
            // Stopping never hangs on a wait.
        }
    }

    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already pending.
        }
    }

    /// <summary>Completes when every dispatched occurrence of this process has finished (tests, shutdown).</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            var pending = _inflight.Values.ToArray();
            if (pending.Length == 0)
            {
                return;
            }

            await Task.WhenAll(pending);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                await ScanAsync(cancellationToken);
                var next = _store.NextWake();
                var now = _time.GetUtcNow();
                delay = next is null ? TimeSpan.FromHours(1) : next.Value - now;
                delay = delay < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : delay > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : delay;
                _log($"scheduler: next wake {(next is null ? "none" : next.Value.ToString("u"))}");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception failure)
            {
                _log("scheduler: scan failed " + failure.GetType().Name);
                delay = TimeSpan.FromSeconds(30);
            }

            try
            {
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var waitWake = _wake.WaitAsync(timer.Token);
                var waitTime = Task.Delay(delay, _time, timer.Token);
                await Task.WhenAny(waitWake, waitTime);
                await timer.CancelAsync();
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Finds work left by a stop or crash. A claimed occurrence that never started is dispatched; one that was running is a command with
    /// an unknown outcome (never replayed) or a reminder (delivered again only to channels that have not confirmed).
    /// </summary>
    public void Recover()
    {
        foreach (var occurrence in _store.Open())
        {
            var task = _store.Get(occurrence.TaskId);
            if (task is null)
            {
                continue;
            }

            switch (occurrence.Status)
            {
                case OccurrenceStatus.Claimed:
                    _log($"scheduler: recovered claimed occurrence of #{task.Ref}");
                    Dispatch(task, occurrence with { Late = true });
                    break;
                case OccurrenceStatus.Running or OccurrenceStatus.AwaitingApproval when task.Action == ScheduleAction.Command:
                    RecoverCommand(task, occurrence);
                    break;
                case OccurrenceStatus.Running or OccurrenceStatus.AwaitingApproval:
                    _log($"scheduler: re-delivering reminder of #{task.Ref} after restart");
                    Dispatch(task, occurrence with { Status = OccurrenceStatus.Claimed, Late = true });
                    break;
            }
        }
    }

    // A command that was running when the runtime stopped is classified from the authoritative execution record, not assumed.
    private void RecoverCommand(ScheduledTask task, ScheduledOccurrence occurrence)
    {
        var verdict = Handler is null
            ? Reconciliation.Unknown
            : Handler.ReconcileAsync(task, occurrence, _stop.Token).GetAwaiter().GetResult();
        var now = _time.GetUtcNow();
        switch (verdict.Kind)
        {
            case ReconciliationKind.NotInvoked:
                _log($"scheduler: occurrence of #{task.Ref} had not invoked anything: dispatching again");
                Dispatch(task, occurrence with { Status = OccurrenceStatus.Claimed, Late = true, Detail = "recovered: the capability was not invoked" });
                break;
            case ReconciliationKind.Decided:
                var decided = occurrence with { Status = verdict.Outcome!.Status, CompletedAtUtc = now, Detail = verdict.Outcome.Detail };
                _store.SaveOccurrence(decided);
                _log($"scheduler: occurrence of #{task.Ref} settled from the execution record -> {decided.Status}");
                Raise(decided.Status == OccurrenceStatus.Succeeded ? ScheduleEventKind.OccurrenceSucceeded : ScheduleEventKind.OccurrenceFailed, task, decided);
                FinishTask(task, decided);
                break;
            default:
                var unknown = occurrence with { Status = OccurrenceStatus.UnknownOutcome, CompletedAtUtc = now, Detail = "the runtime stopped while this may have been executing; its effect is unknown and it is not repeated" };
                _store.SaveOccurrence(unknown);
                _log($"scheduler: occurrence of #{task.Ref} left running -> UnknownOutcome");
                Raise(ScheduleEventKind.OccurrenceUnknown, task, unknown);
                FinishTask(task, unknown);
                break;
        }
    }

    /// <summary>Handles everything due now: claims occurrences (applying misfire and concurrency policy) and dispatches them.</summary>
    public async Task<int> ScanAsync(CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken);
        try
        {
            var now = _time.GetUtcNow();
            var dispatched = 0;
            foreach (var task in _store.Due(now))
            {
                if (ProcessDue(task, now))
                {
                    dispatched++;
                }
            }

            foreach (var retry in _store.Open().Where(o => o.Status == OccurrenceStatus.RetryWait && o.NextAttemptUtc <= now))
            {
                if (_store.Get(retry.TaskId) is { } owner)
                {
                    Dispatch(owner, retry with { Status = OccurrenceStatus.Claimed });
                    dispatched++;
                }
            }

            return dispatched;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private bool ProcessDue(ScheduledTask task, DateTimeOffset now)
    {
        var zone = Recurrence.ResolveZone(task.TimeZoneId);
        var first = task.NextOccurrenceUtc!.Value;
        var due = new List<DateTimeOffset> { first };
        if (task.Definition.Kind != ScheduleKind.Once)
        {
            due.AddRange(Recurrence.Between(task.Definition, zone, first, now));
        }

        var latest = due[^1];
        var lateBy = now - latest;
        DateTimeOffset? fire = null;
        string? skipReason = null;
        if (due.Count == 1 && lateBy <= OnTimeGrace)
        {
            fire = latest;
        }
        else if (task.Definition.Kind == ScheduleKind.Once)
        {
            fire = latest;
        }
        else
        {
            switch (task.Misfire)
            {
                case MisfirePolicy.FireOnceWhenResumed:
                    fire = latest;
                    break;
                case MisfirePolicy.SkipMissedAndResume:
                    if (due.Count == 1)
                    {
                        fire = latest;
                    }
                    else
                    {
                        skipReason = $"missed {due.Count} while JARVIS was not running";
                    }

                    break;
                default:
                    if (lateBy <= TimeSpan.FromMinutes(task.RelevanceMinutes))
                    {
                        fire = latest;
                    }
                    else
                    {
                        skipReason = $"missed {due.Count} and the latest is no longer relevant";
                    }

                    break;
            }
        }

        var next = Recurrence.NextAfter(task.Definition, zone, now);
        var finished = next is null && task.Definition.Kind != ScheduleKind.Once;
        var advanced = task with
        {
            NextOccurrenceUtc = next,
            LastOccurrenceUtc = latest,
            Version = task.Version + 1,
            UpdatedAtUtc = now,
            Status = finished ? ScheduleStatus.Completed : task.Status,
        };

        // A command whose previous occurrence is still open: skip it, or let exactly one wait.
        var openForTask = task.Action == ScheduleAction.Command ? _store.Open().Where(o => o.TaskId == task.Id).ToList() : [];
        var busy = openForTask.Count > 0;
        var queued = false;
        var late = lateBy > OnTimeGrace;
        ScheduledOccurrence occurrence;
        if (fire is null)
        {
            occurrence = NewOccurrence(task, latest, now, late) with
            {
                Status = OccurrenceStatus.Skipped,
                CompletedAtUtc = now,
                Detail = skipReason,
            };
        }
        else if (busy && (task.Concurrency == ConcurrencyPolicy.SkipIfRunning || openForTask.Any(o => o.Status == OccurrenceStatus.Claimed)))
        {
            occurrence = NewOccurrence(task, fire.Value, now, late) with
            {
                Status = OccurrenceStatus.Skipped,
                CompletedAtUtc = now,
                Detail = "the previous occurrence is still running",
            };
        }
        else
        {
            occurrence = NewOccurrence(task, fire.Value, now, late);
            queued = busy;
        }

        var result = _store.Claim(advanced, task.Version, occurrence);
        if (result != ClaimResult.Claimed)
        {
            _log($"scheduler: claim of #{task.Ref} not taken ({result})");
            return false;
        }

        _log($"scheduler: occurrence of #{task.Ref} {occurrence.Status} for {occurrence.ScheduledForUtc:u}{(late ? " (late)" : string.Empty)}");
        if (occurrence.Status == OccurrenceStatus.Skipped)
        {
            Raise(ScheduleEventKind.OccurrenceSkipped, advanced, occurrence);
            return false;
        }

        Raise(ScheduleEventKind.OccurrenceDue, advanced, occurrence);
        if (queued)
        {
            _log($"scheduler: occurrence of #{task.Ref} queued behind the running one");
            return false;
        }

        Dispatch(advanced, occurrence);
        return true;
    }

    private static ScheduledOccurrence NewOccurrence(ScheduledTask task, DateTimeOffset scheduledFor, DateTimeOffset now, bool late) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        TaskId = task.Id,
        ScheduledForUtc = scheduledFor,
        ClaimedAtUtc = now,
        Late = late,
    };

    private void Dispatch(ScheduledTask task, ScheduledOccurrence occurrence)
    {
        if (Handler is null)
        {
            return;
        }

        var key = occurrence.Id;
        _inflight[key] = Task.Run(async () =>
        {
            try
            {
                await ExecuteAsync(task, occurrence);
            }
            catch (Exception failure)
            {
                _log("scheduler: dispatch failed " + failure.GetType().Name);
            }
            finally
            {
                _inflight.TryRemove(key, out _);
            }
        });
    }

    private async Task ExecuteAsync(ScheduledTask snapshot, ScheduledOccurrence occurrence)
    {
        var task = _store.Get(snapshot.Id) ?? snapshot;
        if (task.Status == ScheduleStatus.Cancelled)
        {
            _store.SaveOccurrence(occurrence with { Status = OccurrenceStatus.Cancelled, CompletedAtUtc = _time.GetUtcNow(), Detail = "schedule cancelled" });
            return;
        }

        var attempt = occurrence.Attempt + 1;
        var progress = new Progress(this, task, occurrence with { Status = OccurrenceStatus.Running, StartedAtUtc = _time.GetUtcNow(), Attempt = attempt });
        _store.SaveOccurrence(progress.Current);
        Raise(ScheduleEventKind.OccurrenceStarted, task, progress.Current);
        OccurrenceOutcome outcome;
        try
        {
            outcome = await Handler!.HandleAsync(task, progress.Current, progress, _stop.Token);
        }
        catch (OperationCanceledException)
        {
            // The runtime is stopping: what ran is not known to have finished.
            outcome = task.Action == ScheduleAction.Command ? OccurrenceOutcome.Unknown("the runtime stopped") : OccurrenceOutcome.Retry("the runtime stopped");
        }
        catch (Exception failure)
        {
            outcome = OccurrenceOutcome.Failed("handler failed: " + failure.GetType().Name);
        }

        var now = _time.GetUtcNow();
        var current = progress.Current;
        if (outcome.Status == OccurrenceStatus.AwaitingApproval)
        {
            // Waiting for the owner is not an end: the occurrence stays open and visible.
            _store.SaveOccurrence(current with { Status = OccurrenceStatus.AwaitingApproval, Detail = outcome.Detail });
            return;
        }

        if (outcome.Status == OccurrenceStatus.RetryWait)
        {
            if (attempt >= MaxAttempts)
            {
                outcome = OccurrenceOutcome.Failed((outcome.Detail ?? "delivery failed") + " (gave up)");
            }
            else
            {
                var backoff = TimeSpan.FromMinutes(Math.Pow(2, attempt - 1));
                var waiting = current with { Status = OccurrenceStatus.RetryWait, NextAttemptUtc = now + backoff, Detail = outcome.Detail };
                _store.SaveOccurrence(waiting);
                _log($"scheduler: #{task.Ref} retry {attempt}/{MaxAttempts} in {backoff.TotalMinutes:0} min");
                Wake();
                return;
            }
        }

        var final = current with { Status = outcome.Status, CompletedAtUtc = now, Detail = outcome.Detail };
        _store.SaveOccurrence(final);
        Raise(final.Status switch
        {
            OccurrenceStatus.Delivered => ScheduleEventKind.OccurrenceDelivered,
            OccurrenceStatus.Succeeded => ScheduleEventKind.OccurrenceSucceeded,
            OccurrenceStatus.UnknownOutcome => ScheduleEventKind.OccurrenceUnknown,
            _ => ScheduleEventKind.OccurrenceFailed,
        }, task, final);
        FinishTask(task, final);
        DispatchQueued(task.Id);
        Wake();
    }

    // At most one occurrence waits behind a running one (QueueOne); it starts when the running one ends.
    private void DispatchQueued(string taskId)
    {
        var open = _store.Open().Where(o => o.TaskId == taskId).ToList();
        if (open.Count > 0 && open.All(o => o.Status == OccurrenceStatus.Claimed) && _store.Get(taskId) is { } task && !_inflight.ContainsKey(open[0].Id))
        {
            Dispatch(task, open[0]);
        }
    }

    // A one-time schedule ends with its occurrence (completed, or failed when it could not be delivered).
    private void FinishTask(ScheduledTask task, ScheduledOccurrence occurrence)
    {
        if (task.Definition.Kind != ScheduleKind.Once || task.Status != ScheduleStatus.Active || task.NextOccurrenceUtc is not null)
        {
            return;
        }

        Mutate(task.Id, t => t.Status == ScheduleStatus.Active && t.NextOccurrenceUtc is null
            ? t with { Status = occurrence.Status is OccurrenceStatus.Delivered or OccurrenceStatus.Succeeded ? ScheduleStatus.Completed : ScheduleStatus.Failed }
            : null, ScheduleEventKind.Updated);
    }

    private static MisfirePolicy DefaultMisfire(ScheduleDefinition d) => d.Kind switch
    {
        ScheduleKind.Once => MisfirePolicy.FireOnceWhenResumed,
        ScheduleKind.Interval when d.IntervalMinutes < 360 => MisfirePolicy.SkipMissedAndResume,
        ScheduleKind.Interval => MisfirePolicy.FireOnceWhenResumed,
        _ => MisfirePolicy.FireLatestMissedOnce,
    };

    private static DateTimeOffset TruncateToMilliseconds(DateTimeOffset t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerMillisecond, t.Offset);

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..length];

    private void Raise(ScheduleEventKind kind, ScheduledTask task, ScheduledOccurrence? occurrence = null)
    {
        try
        {
            Changed?.Invoke(new ScheduleEvent(kind, task.Id, task.Ref, task.Title, occurrence?.Id, occurrence?.Detail, occurrence?.Late ?? false));
        }
        catch (Exception)
        {
            // A subscriber never affects scheduling.
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _wake.Dispose();
        _scanGate.Dispose();
    }

    private sealed class Progress(SchedulerService owner, ScheduledTask task, ScheduledOccurrence start) : IOccurrenceProgress
    {
        private readonly object _gate = new();
        private ScheduledOccurrence _current = start;

        public ScheduledOccurrence Current
        {
            get
            {
                lock (_gate)
                {
                    return _current;
                }
            }
        }

        public void Started(string? executionRef) => Update(c => c with { ExecutionRef = executionRef });

        public void AwaitingApproval()
        {
            Update(c => c with { Status = OccurrenceStatus.AwaitingApproval });
            owner.Raise(ScheduleEventKind.OccurrenceWaitingForApproval, task, Current);
        }

        public void Delivery(string channel, string state) =>
            Update(c => c with { Delivery = new Dictionary<string, string>(c.Delivery) { [channel] = state } });

        private void Update(Func<ScheduledOccurrence, ScheduledOccurrence> change)
        {
            lock (_gate)
            {
                _current = change(_current);
                owner._store.SaveOccurrence(_current);
            }
        }
    }
}