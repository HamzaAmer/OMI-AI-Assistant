using Jarvis.Infrastructure.Runtime;
using Jarvis.Scheduling;

namespace Jarvis.Infrastructure.Tests;

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;

    public void Set(DateTimeOffset value) => _now = value;
}

internal sealed class RecordingHandler : IOccurrenceHandler
{
    private readonly object _gate = new();
    public readonly List<(int Ref, DateTimeOffset For, bool Late, int Attempt)> Calls = [];
    public Func<ScheduledTask, ScheduledOccurrence, Task<OccurrenceOutcome>>? Behavior { get; set; }

    public Func<ScheduledTask, ScheduledOccurrence, Reconciliation>? Reconcile { get; set; }

    public Task<Reconciliation> ReconcileAsync(ScheduledTask task, ScheduledOccurrence occurrence, CancellationToken cancellationToken) =>
        Task.FromResult(Reconcile?.Invoke(task, occurrence) ?? Reconciliation.Unknown);

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return Calls.Count;
            }
        }
    }

    public async Task<OccurrenceOutcome> HandleAsync(ScheduledTask task, ScheduledOccurrence occurrence, IOccurrenceProgress progress, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Calls.Add((task.Ref, occurrence.ScheduledForUtc, occurrence.Late, occurrence.Attempt));
        }

        return Behavior is { } behavior
            ? await behavior(task, occurrence)
            : task.Action == ScheduleAction.Reminder ? OccurrenceOutcome.Delivered() : OccurrenceOutcome.Succeeded();
    }
}

public sealed class SchedulingEngineTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "jarvis-sched-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ManualTime _time = new(T0);
    private readonly RecordingHandler _handler = new();
    private readonly List<ScheduleEvent> _events = [];

    public SchedulingEngineTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, true);
        }
        catch (IOException)
        {
        }
    }

    private string DatabasePath => Path.Combine(_directory, "jarvis.db");

    private SchedulerService NewScheduler(bool withHandler = true)
    {
        var scheduler = new SchedulerService(new SqliteScheduleStore(new SqliteDatabase(DatabasePath)), _time);
        scheduler.SetTimeZone("UTC");
        scheduler.Changed += e =>
        {
            lock (_events)
            {
                _events.Add(e);
            }
        };
        if (withHandler)
        {
            scheduler.Handler = _handler;
        }

        return scheduler;
    }

    private static ScheduleSpec In(int minutes) => new(ScheduleKind.Once, RelativeMinutes: minutes);

    private static ScheduleSpec Every(int minutes) => new(ScheduleKind.Interval, IntervalMinutes: minutes);

    private static ScheduleSpec DailyAt(int hour) => new(ScheduleKind.Daily, Time: new TimeSpan(hour, 0, 0));

    private static SchedulerService.CreateRequest Reminder(ScheduleSpec spec, string title = "اشرب ماء") =>
        new(title, title, ScheduleAction.Reminder, spec, "test", "UTC");

    private static SchedulerService.CreateRequest Command(ScheduleSpec spec, string request = "شن مستوى الصوت") =>
        new(request, request, ScheduleAction.Command, spec, "test", "UTC");

    // ------------------------------------------------------------------ durability and restart

    [Fact]
    public async Task A_one_time_reminder_survives_a_restart_and_fires_once()
    {
        using (var first = NewScheduler())
        {
            first.Create(Reminder(In(30)));
        }

        _time.Advance(TimeSpan.FromMinutes(30));
        using var restarted = NewScheduler();
        Assert.Equal(ScheduleStatus.Active, restarted.Find(1)!.Status);

        await restarted.ScanAsync();
        await restarted.WhenIdleAsync();

        Assert.Equal(1, _handler.Count);
        Assert.Equal(ScheduleStatus.Completed, restarted.Find(1)!.Status);
        var occurrence = Assert.Single(restarted.History(restarted.Find(1)!.Id));
        Assert.Equal(OccurrenceStatus.Delivered, occurrence.Status);
        Assert.False(occurrence.Late);
    }

    [Fact]
    public async Task A_recurring_schedule_survives_a_restart_and_keeps_its_cadence()
    {
        using (var first = NewScheduler())
        {
            first.Create(Reminder(DailyAt(18)));
        }

        _time.Set(new DateTimeOffset(2026, 10, 15, 18, 0, 5, TimeSpan.Zero));
        using var restarted = NewScheduler();
        await restarted.ScanAsync();
        await restarted.WhenIdleAsync();

        Assert.Equal(1, _handler.Count);
        var task = restarted.Find(1)!;
        Assert.Equal(ScheduleStatus.Active, task.Status);
        Assert.Equal(new DateTimeOffset(2026, 10, 16, 18, 0, 0, TimeSpan.Zero), task.NextOccurrenceUtc);
    }

    [Fact]
    public async Task Duplicate_scans_never_create_or_run_an_occurrence_twice()
    {
        using var scheduler = NewScheduler();
        scheduler.Create(Reminder(In(10)));
        _time.Advance(TimeSpan.FromMinutes(10));

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => scheduler.ScanAsync()));
        await scheduler.WhenIdleAsync();

        Assert.Equal(1, _handler.Count);
        Assert.Single(scheduler.History(scheduler.Find(1)!.Id));
    }

    [Fact]
    public void A_stale_claim_and_a_duplicate_occurrence_change_nothing()
    {
        using var scheduler = NewScheduler();
        var task = scheduler.Create(Reminder(Every(60)))!;
        var store = scheduler.Store;
        var occurrence = new ScheduledOccurrence { Id = "o1", TaskId = task.Id, ScheduledForUtc = T0.AddHours(1) };

        var first = store.Claim(task with { Version = task.Version + 1 }, task.Version, occurrence);
        var stale = store.Claim(task with { Version = task.Version + 1 }, task.Version, occurrence with { Id = "o2" });
        var duplicate = store.Claim(task with { Version = task.Version + 2 }, task.Version + 1, occurrence with { Id = "o3" });

        Assert.Equal(ClaimResult.Claimed, first);
        Assert.Equal(ClaimResult.StaleVersion, stale);
        Assert.Equal(ClaimResult.Duplicate, duplicate);
        Assert.Equal(task.Version + 1, store.Get(task.Id)!.Version);
        Assert.Single(store.OccurrencesOf(task.Id));
    }

    [Fact]
    public async Task A_crash_after_the_claim_and_before_the_dispatch_is_recovered_without_a_duplicate()
    {
        using (var crashing = NewScheduler(withHandler: false))
        {
            crashing.Create(Reminder(In(5)));
            _time.Advance(TimeSpan.FromMinutes(5));
            await crashing.ScanAsync();
            var claimed = Assert.Single(crashing.History(crashing.Find(1)!.Id));
            Assert.Equal(OccurrenceStatus.Claimed, claimed.Status);
        }

        using var restarted = NewScheduler();
        restarted.Recover();
        await restarted.WhenIdleAsync();
        await restarted.ScanAsync();
        await restarted.WhenIdleAsync();

        Assert.Equal(1, _handler.Count);
        Assert.Equal(OccurrenceStatus.Delivered, Assert.Single(restarted.History(restarted.Find(1)!.Id)).Status);
    }

    [Fact]
    public async Task A_delivered_reminder_is_not_delivered_again_after_another_restart()
    {
        using (var first = NewScheduler())
        {
            first.Create(Reminder(In(1)));
            _time.Advance(TimeSpan.FromMinutes(1));
            await first.ScanAsync();
            await first.WhenIdleAsync();
        }

        using var second = NewScheduler();
        second.Recover();
        await second.ScanAsync();
        await second.WhenIdleAsync();

        Assert.Equal(1, _handler.Count);
    }

    [Fact]
    public async Task A_command_that_was_running_at_the_crash_is_an_unknown_outcome_and_is_never_replayed()
    {
        using (var first = NewScheduler())
        {
            var gate = new TaskCompletionSource<OccurrenceOutcome>();
            _handler.Behavior = (_, _) => gate.Task;
            first.Create(Command(In(1)));
            _time.Advance(TimeSpan.FromMinutes(1));
            await first.ScanAsync();
            await WaitUntil(() => first.History(first.Find(1)!.Id).Any(o => o.Status == OccurrenceStatus.Running));
            // The process "dies" here: the command is Running in the database, its result never arrives.
        }

        _handler.Behavior = null;
        var callsBefore = _handler.Count;
        using var restarted = NewScheduler();
        restarted.Recover();
        await restarted.ScanAsync();
        await restarted.WhenIdleAsync();

        var occurrence = Assert.Single(restarted.History(restarted.Find(1)!.Id));
        Assert.Equal(OccurrenceStatus.UnknownOutcome, occurrence.Status);
        Assert.Equal(callsBefore, _handler.Count);
        Assert.Equal(ScheduleStatus.Failed, restarted.Find(1)!.Status);
    }

    // ------------------------------------------------------------------ misfires

    [Fact]
    public async Task An_overdue_one_time_reminder_fires_once_when_jarvis_is_back_marked_late()
    {
        using var scheduler = NewScheduler();
        scheduler.Create(Reminder(In(10)));
        _time.Advance(TimeSpan.FromMinutes(40));

        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();
        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();

        Assert.Equal(1, _handler.Count);
        Assert.True(Assert.Single(scheduler.History(scheduler.Find(1)!.Id)).Late);
    }

    [Fact]
    public async Task Eight_missed_hours_of_a_thirty_minute_schedule_do_not_fire_sixteen_times()
    {
        using var scheduler = NewScheduler();
        scheduler.Create(Reminder(Every(30)));
        _time.Advance(TimeSpan.FromHours(8) + TimeSpan.FromMinutes(10));

        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();

        Assert.Equal(0, _handler.Count);
        var history = scheduler.History(scheduler.Find(1)!.Id);
        Assert.Equal(OccurrenceStatus.Skipped, Assert.Single(history).Status);
        // The next occurrence is simply the next future one on the same cadence.
        Assert.Equal(T0.AddHours(8).AddMinutes(30), scheduler.Find(1)!.NextOccurrenceUtc);
    }

    [Fact]
    public async Task A_missed_daily_reminder_fires_once_if_still_relevant_and_is_skipped_if_not()
    {
        using var scheduler = NewScheduler();
        scheduler.Create(Reminder(DailyAt(14)));
        _time.Set(new DateTimeOffset(2026, 10, 15, 17, 0, 0, TimeSpan.Zero));
        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();
        Assert.Equal(1, _handler.Count);

        // Two days later, 20 hours after the missed one: no longer relevant.
        _time.Set(new DateTimeOffset(2026, 10, 17, 10, 0, 0, TimeSpan.Zero));
        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();

        Assert.Equal(1, _handler.Count);
        Assert.Equal(new DateTimeOffset(2026, 10, 17, 14, 0, 0, TimeSpan.Zero), scheduler.Find(1)!.NextOccurrenceUtc);
    }

    // ------------------------------------------------------------------ management

    [Fact]
    public async Task A_cancelled_schedule_never_fires_and_cannot_be_resumed()
    {
        using var scheduler = NewScheduler();
        var task = scheduler.Create(Reminder(In(5)))!;
        Assert.NotNull(scheduler.Cancel(task.Id));
        _time.Advance(TimeSpan.FromMinutes(10));

        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();

        Assert.Equal(0, _handler.Count);
        Assert.Null(scheduler.Resume(task.Id));
        Assert.Equal(ScheduleStatus.Cancelled, scheduler.Find(1)!.Status);
    }

    [Fact]
    public async Task Cancelling_after_the_claim_and_before_the_dispatch_stops_the_occurrence()
    {
        using (var first = NewScheduler(withHandler: false))
        {
            var task = first.Create(Reminder(In(5)))!;
            _time.Advance(TimeSpan.FromMinutes(5));
            await first.ScanAsync();
            first.Cancel(task.Id);
        }

        using var restarted = NewScheduler();
        restarted.Recover();
        await restarted.WhenIdleAsync();

        Assert.Equal(0, _handler.Count);
    }

    [Fact]
    public async Task Pause_stops_firing_and_resume_continues_at_the_next_future_time_without_catching_up()
    {
        using var scheduler = NewScheduler();
        var task = scheduler.Create(Reminder(Every(60)))!;
        scheduler.Pause(task.Id);
        _time.Advance(TimeSpan.FromHours(5));
        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();
        Assert.Equal(0, _handler.Count);

        var resumed = scheduler.Resume(task.Id)!;

        Assert.Equal(ScheduleStatus.Active, resumed.Status);
        Assert.Equal(T0.AddHours(6), resumed.NextOccurrenceUtc);
        await scheduler.ScanAsync();
        Assert.Equal(0, _handler.Count);
    }

    [Fact]
    public async Task Editing_recalculates_the_next_time_bumps_the_version_and_leaves_history_alone()
    {
        using var scheduler = NewScheduler();
        var task = scheduler.Create(Reminder(DailyAt(9)))!;
        _time.Set(new DateTimeOffset(2026, 10, 16, 9, 0, 1, TimeSpan.Zero));
        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();
        var before = scheduler.History(task.Id).Single();

        var edited = scheduler.Edit(task.Id, DailyAt(18))!;

        Assert.True(edited.Version > task.Version);
        Assert.Equal(new DateTimeOffset(2026, 10, 16, 18, 0, 0, TimeSpan.Zero), edited.NextOccurrenceUtc);
        var after = scheduler.History(task.Id).Single();
        Assert.Equal((before.Id, before.ScheduledForUtc, before.Status, before.CompletedAtUtc), (after.Id, after.ScheduledForUtc, after.Status, after.CompletedAtUtc));
    }

    [Fact]
    public void Two_writers_with_the_same_version_cannot_both_win()
    {
        using var scheduler = NewScheduler();
        var task = scheduler.Create(Reminder(DailyAt(9)))!;
        var store = scheduler.Store;

        var desktop = store.Update(task with { Title = "from desktop", Version = task.Version + 1 }, task.Version);
        var telegram = store.Update(task with { Title = "from telegram", Version = task.Version + 1 }, task.Version);

        Assert.True(desktop);
        Assert.False(telegram);
        Assert.Equal("from desktop", store.Get(task.Id)!.Title);
    }

    [Fact]
    public void References_are_short_stable_and_never_reused_and_the_time_zone_is_saved()
    {
        using var scheduler = NewScheduler();
        var one = scheduler.Create(Reminder(In(5), "a"))!;
        var two = scheduler.Create(Reminder(In(6), "b"))!;
        scheduler.Cancel(two.Id);
        var three = scheduler.Create(Reminder(In(7), "c"))!;

        Assert.Equal([1, 2, 3], new[] { one.Ref, two.Ref, three.Ref });
        Assert.True(scheduler.SetTimeZone("Eastern Standard Time"));
        Assert.Equal("Eastern Standard Time", new SchedulerService(new SqliteScheduleStore(new SqliteDatabase(DatabasePath)), _time).TimeZoneId);
        Assert.False(scheduler.SetTimeZone("Nowhere/Land"));
    }

    // ------------------------------------------------------------------ retries, concurrency, outcomes

    [Fact]
    public async Task A_transient_delivery_failure_retries_with_backoff_and_gives_up_after_the_bound()
    {
        using var scheduler = NewScheduler();
        _handler.Behavior = (_, _) => Task.FromResult(OccurrenceOutcome.Retry("channels down"));
        scheduler.Create(Reminder(In(1)));
        _time.Advance(TimeSpan.FromMinutes(1));

        for (var round = 0; round < SchedulerService.MaxAttempts + 2; round++)
        {
            await scheduler.ScanAsync();
            await scheduler.WhenIdleAsync();
            _time.Advance(TimeSpan.FromMinutes(20));
        }

        Assert.Equal(SchedulerService.MaxAttempts, _handler.Count);
        var occurrence = Assert.Single(scheduler.History(scheduler.Find(1)!.Id));
        Assert.Equal(OccurrenceStatus.Failed, occurrence.Status);
        Assert.Equal(ScheduleStatus.Failed, scheduler.Find(1)!.Status);
    }

    [Fact]
    public async Task A_command_still_running_makes_the_next_occurrence_skip_by_default()
    {
        using var scheduler = NewScheduler();
        var gate = new TaskCompletionSource<OccurrenceOutcome>();
        _handler.Behavior = (_, _) => gate.Task;
        var task = scheduler.Create(Command(Every(5)))!;
        _time.Advance(TimeSpan.FromMinutes(5));
        await scheduler.ScanAsync();
        await WaitUntil(() => _handler.Count == 1);

        _time.Advance(TimeSpan.FromMinutes(5));
        await scheduler.ScanAsync();

        Assert.Equal(1, _handler.Count);
        Assert.Contains(scheduler.History(task.Id), o => o.Status == OccurrenceStatus.Skipped);
        gate.SetResult(OccurrenceOutcome.Succeeded());
        await scheduler.WhenIdleAsync();
    }

    [Fact]
    public async Task Queue_one_runs_exactly_one_waiting_occurrence_after_the_running_one_ends()
    {
        using var scheduler = NewScheduler();
        var first = new TaskCompletionSource<OccurrenceOutcome>();
        var calls = 0;
        _handler.Behavior = (_, _) => ++calls == 1 ? first.Task : Task.FromResult(OccurrenceOutcome.Succeeded());
        var task = scheduler.Create(Command(Every(5)))!;
        // Same task, queue-one policy.
        scheduler.Store.Update(task with { Concurrency = ConcurrencyPolicy.QueueOne, Version = task.Version + 1 }, task.Version);
        _time.Advance(TimeSpan.FromMinutes(5));
        await scheduler.ScanAsync();
        await WaitUntil(() => _handler.Count == 1);
        _time.Advance(TimeSpan.FromMinutes(5));
        await scheduler.ScanAsync();
        _time.Advance(TimeSpan.FromMinutes(5));
        await scheduler.ScanAsync();
        Assert.Equal(1, _handler.Count);

        first.SetResult(OccurrenceOutcome.Succeeded());
        await WaitUntil(() => _handler.Count == 2);
        await scheduler.WhenIdleAsync();

        Assert.Equal(2, _handler.Count);
        Assert.Contains(scheduler.History(task.Id), o => o.Status == OccurrenceStatus.Skipped);
    }

    [Fact]
    public async Task Events_are_domain_events_only()
    {
        using var scheduler = NewScheduler();
        var task = scheduler.Create(Reminder(In(1)))!;
        scheduler.Pause(task.Id);
        scheduler.Resume(task.Id);
        _time.Advance(TimeSpan.FromMinutes(2));
        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();

        ScheduleEventKind[] kinds;
        lock (_events)
        {
            kinds = [.. _events.Select(e => e.Kind)];
        }

        Assert.Contains(ScheduleEventKind.Created, kinds);
        Assert.Contains(ScheduleEventKind.Paused, kinds);
        Assert.Contains(ScheduleEventKind.Resumed, kinds);
        Assert.Contains(ScheduleEventKind.OccurrenceDue, kinds);
        Assert.Contains(ScheduleEventKind.OccurrenceDelivered, kinds);
    }

    [Fact]
    public async Task The_background_loop_wakes_for_a_new_schedule_without_polling()
    {
        var real = TimeProvider.System;
        var store = new SqliteScheduleStore(new SqliteDatabase(Path.Combine(_directory, "loop.db")));
        using var scheduler = new SchedulerService(store, real) { Handler = _handler };
        scheduler.SetTimeZone("UTC");
        scheduler.Start();
        await Task.Delay(100);

        scheduler.Create(Reminder(new ScheduleSpec(ScheduleKind.Once, RelativeMinutes: 0), "x") with { Spec = new ScheduleSpec(ScheduleKind.Once, RelativeMinutes: 1) });
        // Re-time it into the near future and wake the engine: it must fire without any further input.
        var task = scheduler.Find(1)!;
        store.Update(task with { NextOccurrenceUtc = real.GetUtcNow().AddMilliseconds(300), Version = task.Version + 1 }, task.Version);
        scheduler.Wake();

        await WaitUntil(() => _handler.Count == 1, seconds: 8);
        await scheduler.StopAsync();
        Assert.Equal(1, _handler.Count);
    }

    // ------------------------------------------------------------------ structured recovery of a command that was running

    private async Task<SchedulerService> LeaveRunningAsync(ScheduleSpec spec, string linkage)
    {
        var first = NewScheduler();
        var gate = new TaskCompletionSource<OccurrenceOutcome>();
        _handler.Behavior = (_, _) => gate.Task;
        first.Create(Command(spec));
        _time.Advance(TimeSpan.FromMinutes(5));
        await first.ScanAsync();
        await WaitUntil(() => first.History(first.Find(1)!.Id).Any(o => o.Status == OccurrenceStatus.Running));
        if (linkage.Length > 0)
        {
            var running = first.History(first.Find(1)!.Id).Single();
            first.Store.SaveOccurrence(running with { ExecutionRef = linkage });
        }

        // The process "dies": nothing ever completes the gate.
        return first;
    }

    [Fact]
    public async Task A_command_that_had_invoked_nothing_is_dispatched_again_safely()
    {
        using var crashed = await LeaveRunningAsync(In(5), string.Empty);
        _handler.Behavior = null;
        _handler.Reconcile = (_, _) => Reconciliation.NotInvoked;
        var before = _handler.Count;

        using var restarted = NewScheduler();
        restarted.Recover();
        await restarted.WhenIdleAsync();

        Assert.Equal(before + 1, _handler.Count);
        Assert.Equal(OccurrenceStatus.Succeeded, Assert.Single(restarted.History(restarted.Find(1)!.Id)).Status);
    }

    [Fact]
    public async Task A_confirmed_success_followed_by_a_bookkeeping_crash_is_settled_from_the_record_and_not_run_again()
    {
        using var crashed = await LeaveRunningAsync(In(5), "task-42");
        _handler.Behavior = null;
        _handler.Reconcile = (_, o) => o.ExecutionRef == "task-42"
            ? Reconciliation.Decided(OccurrenceOutcome.Succeeded("confirmed by the execution record"))
            : Reconciliation.Unknown;
        var before = _handler.Count;

        using var restarted = NewScheduler();
        restarted.Recover();
        await restarted.WhenIdleAsync();

        Assert.Equal(before, _handler.Count);
        var occurrence = Assert.Single(restarted.History(restarted.Find(1)!.Id));
        Assert.Equal(OccurrenceStatus.Succeeded, occurrence.Status);
        Assert.Equal("task-42", occurrence.ExecutionRef);
        Assert.Equal(ScheduleStatus.Completed, restarted.Find(1)!.Status);
    }

    [Fact]
    public async Task A_possible_invocation_is_never_replayed_and_a_recurring_schedule_moves_on_to_its_next_occurrence()
    {
        using var crashed = await LeaveRunningAsync(Every(5), "tool:memory_forget");
        _handler.Behavior = null;
        _handler.Reconcile = (_, _) => Reconciliation.Unknown;
        var before = _handler.Count;

        using var restarted = NewScheduler();
        restarted.Recover();
        await restarted.WhenIdleAsync();

        var first = Assert.Single(restarted.History(restarted.Find(1)!.Id));
        Assert.Equal(OccurrenceStatus.UnknownOutcome, first.Status);
        Assert.Equal(before, _handler.Count);
        // The recurring schedule itself stays active and fires its NEXT occurrence on its normal cadence, not this one again.
        Assert.Equal(ScheduleStatus.Active, restarted.Find(1)!.Status);
        _time.Advance(TimeSpan.FromMinutes(5));
        await restarted.ScanAsync();
        await restarted.WhenIdleAsync();

        var history = restarted.History(restarted.Find(1)!.Id, 10);
        Assert.Equal(2, history.Count);
        Assert.Single(history, o => o.Status == OccurrenceStatus.UnknownOutcome);
        Assert.Single(history, o => o.Status == OccurrenceStatus.Succeeded);
        Assert.NotEqual(history[0].ScheduledForUtc, history[1].ScheduledForUtc);
    }

    [Fact]
    public async Task A_command_waiting_for_the_owner_stays_open_and_is_not_failed()
    {
        using var scheduler = NewScheduler();
        _handler.Behavior = (_, _) => Task.FromResult(OccurrenceOutcome.Waiting("waiting for the owner"));
        scheduler.Create(Command(In(1)));
        _time.Advance(TimeSpan.FromMinutes(1));

        await scheduler.ScanAsync();
        await scheduler.WhenIdleAsync();

        var occurrence = Assert.Single(scheduler.History(scheduler.Find(1)!.Id));
        Assert.Equal(OccurrenceStatus.AwaitingApproval, occurrence.Status);
        Assert.False(occurrence.IsTerminal);
        Assert.Equal(ScheduleStatus.Active, scheduler.Find(1)!.Status);
    }
    private static async Task WaitUntil(Func<bool> condition, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not reached");
            }

            await Task.Delay(10);
        }
    }
}