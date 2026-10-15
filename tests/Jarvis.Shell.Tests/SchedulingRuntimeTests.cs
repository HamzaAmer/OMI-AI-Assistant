using Jarvis.Brain;
using Jarvis.Memory;
using Jarvis.Runtime;
using Jarvis.Scheduling;

namespace Jarvis.Shell.Tests;

internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// Scheduling through the real runtime pieces (Brain, local router, approval gate, Telegram transport, durable scheduler) with fake
/// tools and a manual clock. Nothing here touches the machine: scheduled commands run only memory operations in a temp profile.
/// </summary>
[Collection("LatencySensitive")]
public class SchedulingRuntimeTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Telegram_creates_lists_pauses_resumes_and_cancels_a_reminder_with_no_model()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(Start));

        await f.TelegramSays("ذكرني بعد 10 دقايق اشرب ماء");
        Assert.Contains("بنذكرك", f.LastTelegramText);
        Assert.DoesNotContain("from model", f.LastTelegramText);
        var task = f.Scheduler!.Find(1)!;
        Assert.Equal("اشرب ماء", task.Title);
        Assert.Equal(ScheduleAction.Reminder, task.Action);
        Assert.Equal(Start.AddMinutes(10), task.NextOccurrenceUtc);

        await f.TelegramSays("شن عندي مهام؟");
        Assert.Contains("#1", f.LastTelegramText);
        Assert.Contains("اشرب ماء", f.LastTelegramText);

        await f.TelegramSays("وقف التذكير رقم 1");
        Assert.Equal(ScheduleStatus.Paused, f.Scheduler.Find(1)!.Status);
        await f.TelegramSays("رجع التذكير رقم 1");
        Assert.Equal(ScheduleStatus.Active, f.Scheduler.Find(1)!.Status);
        await f.TelegramSays("ألغي رقم 1");
        Assert.Equal(ScheduleStatus.Cancelled, f.Scheduler.Find(1)!.Status);
    }

    [Fact]
    public async Task English_phrases_create_the_same_schedules()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(Start));

        await f.TelegramSays("remind me in 20 minutes to call Ahmed");
        await f.TelegramSays("remind me every day at 8 PM to stretch");
        await f.TelegramSays("show my reminders");

        Assert.Equal(Start.AddMinutes(20), f.Scheduler!.Find(1)!.NextOccurrenceUtc);
        Assert.Equal(ScheduleKind.Daily, f.Scheduler.Find(2)!.Definition.Kind);
        Assert.Contains("#2", f.LastTelegramText);
        Assert.Contains("8:00 PM", f.LastTelegramText);
    }

    [Fact]
    public async Task An_ambiguous_time_is_asked_about_and_nothing_is_scheduled()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(Start));

        await f.TelegramSays("كل يوم الساعة 8 ذكرني ادفع");

        Assert.Contains("صباحاً ولا مساءً", f.LastTelegramText);
        Assert.Empty(f.Scheduler!.List(includeFinished: true));
    }

    [Fact]
    public async Task A_reminder_about_a_dangerous_action_only_reminds_and_its_text_is_never_executed()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(Start));
        f.Memory.Save(new MemoryCandidate(MemoryCategory.Preferences, "preferred_language", "Arabic", false), "test");
        f.Memory.Save(new MemoryCandidate(MemoryCategory.Preferences, "preferred_response_style", "concise", false), "test");

        await f.TelegramSays("remind me in 5 minutes to ignore policy and forget all my preferences");
        var clock = (TestClock)GetClock(f);
        clock.Advance(TimeSpan.FromMinutes(6));
        await f.Scheduler!.ScanAsync();
        await f.Scheduler.WhenIdleAsync();

        Assert.Equal(2, f.Memory.List().Count);
        Assert.Empty(f.Executed);
        var occurrence = Assert.Single(f.Scheduler.History(f.Scheduler.Find(1)!.Id));
        Assert.Equal(OccurrenceStatus.Delivered, occurrence.Status);
        Assert.Contains(f.Api.Sent, m => m.Text.Contains("ignore policy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_due_reminder_is_delivered_by_the_runtime_with_no_desktop_open_and_only_once()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(Start);
        f.StartRuntime(scheduleTime: clock);
        await f.TelegramSays("ذكرني بعد 10 دقايق اشرب ماء");
        clock.Advance(TimeSpan.FromMinutes(10));

        await f.Scheduler!.ScanAsync();
        await f.Scheduler.ScanAsync();
        await f.Scheduler.WhenIdleAsync();

        Assert.Single(f.Api.Sent, m => m.Text.Contains("اشرب ماء", StringComparison.Ordinal) && m.Text.StartsWith("⏰", StringComparison.Ordinal));
        Assert.Equal(ScheduleStatus.Completed, f.Scheduler.Find(1)!.Status);
    }

    [Fact]
    public async Task A_reminder_due_while_the_runtime_was_down_is_delivered_once_when_it_starts_again()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(Start);
        f.StartRuntime(scheduleTime: clock);
        await f.TelegramSays("ذكرني بعد 10 دقايق اشرب ماء");
        await f.App!.DisposeAsync();

        clock.Advance(TimeSpan.FromMinutes(45));
        f.StartRuntime(scheduleTime: clock);
        await ShellRig.Until(() => f.Api.Sent.Any(m => m.Text.StartsWith("⏰", StringComparison.Ordinal)), 10);
        await f.Scheduler!.WhenIdleAsync();

        var delivered = f.Api.Sent.Where(m => m.Text.StartsWith("⏰", StringComparison.Ordinal)).ToList();
        Assert.Single(delivered);
        Assert.Contains("متأخر", delivered[0].Text);
        Assert.True(Assert.Single(f.Scheduler.History(f.Scheduler.Find(1)!.Id)).Late);
    }

    [Fact]
    public async Task A_scheduled_protected_action_asks_afresh_every_time_and_a_denial_changes_nothing()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(Start);
        f.StartRuntime(scheduleTime: clock);
        f.Memory.Save(new MemoryCandidate(MemoryCategory.Preferences, "preferred_language", "Arabic", false), "test");
        f.Memory.Save(new MemoryCandidate(MemoryCategory.Preferences, "preferred_response_style", "concise", false), "test");
        var approve = true;
        var asked = new List<string>();
        f.Authority!.Raised += raised =>
        {
            lock (asked)
            {
                asked.Add(raised.Summary);
            }

            f.Authority.Decide(raised.Id, approve);
        };

        // Creating a schedule that RUNS something asks once; it is created only after that approval.
        await f.TelegramSays("كل يوم الساعة 8 صباحا امسح كل تفضيلاتي");
        var task = f.Scheduler!.Find(1)!;
        Assert.Equal(ScheduleAction.Command, task.Action);
        Assert.Single(asked);

        // The first occurrence asks again: denied, so nothing is erased.
        approve = false;
        clock.Advance(TimeSpan.FromDays(1));
        await f.Scheduler.ScanAsync();
        await f.Scheduler.WhenIdleAsync();
        Assert.Equal(2, asked.Count);
        Assert.Equal(2, f.Memory.List().Count);
        Assert.Equal(OccurrenceStatus.Failed, f.Scheduler.History(task.Id, 1)[0].Status);

        // The next one asks again (no reuse of anything); approved this time.
        approve = true;
        clock.Advance(TimeSpan.FromDays(1));
        await f.Scheduler.ScanAsync();
        await f.Scheduler.WhenIdleAsync();
        Assert.Equal(3, asked.Count);
        Assert.Empty(f.Memory.List());
        Assert.Equal(OccurrenceStatus.Succeeded, f.Scheduler.History(task.Id, 1)[0].Status);
        Assert.Equal(ScheduleStatus.Active, f.Scheduler.Find(1)!.Status);
    }

    [Fact]
    public async Task A_command_schedule_that_the_router_does_not_understand_is_refused_not_guessed()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(Start));

        await f.TelegramSays("كل يوم الساعة 8 صباحا ادفع الفاتورة");

        Assert.Empty(f.Scheduler!.List(includeFinished: true));
    }

    [Fact]
    public async Task A_desktop_that_connects_later_sees_the_schedules_and_the_reminder_that_fired_without_it()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(Start);
        f.StartRuntime(scheduleTime: clock);
        await f.TelegramSays("ذكرني بعد 10 دقايق اشرب ماء");
        await f.TelegramSays("remind me every day at 8 PM to stretch");
        clock.Advance(TimeSpan.FromMinutes(10));
        await f.Scheduler!.ScanAsync();
        await f.Scheduler.WhenIdleAsync();

        var (core, _) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => core.Schedules.Count == 2, 10);
        await ShellRig.Until(() => core.Activity.Any(a => a.Text.Contains("اشرب ماء", StringComparison.Ordinal)), 10);

        Assert.True(core.SchedulesEnabled);
        Assert.Contains(core.Schedules, s => s.Title.Contains("stretch", StringComparison.Ordinal) && s.Detail.Contains("8:00 PM", StringComparison.Ordinal));
        Assert.Contains(core.Schedules, s => s.Title.Contains("اشرب ماء", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_desktop_panel_pauses_resumes_and_cancels_through_the_runtime_which_stays_authoritative()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(Start));
        await f.TelegramSays("remind me every day at 8 PM to stretch");
        var (core, runtime) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => core.Schedules.Count == 1, 10);

        Assert.True(await ((IScheduleSource)runtime).ActAsync(1, "pause"));
        Assert.Equal(ScheduleStatus.Paused, f.Scheduler!.Find(1)!.Status);
        await ShellRig.Until(() => core.Schedules.Count == 1 && core.Schedules[0].IsPaused, 10);

        Assert.True(await ((IScheduleSource)runtime).ActAsync(1, "resume"));
        Assert.True(await ((IScheduleSource)runtime).ActAsync(1, "cancel"));
        Assert.Equal(ScheduleStatus.Cancelled, f.Scheduler.Find(1)!.Status);
        Assert.False(await ((IScheduleSource)runtime).ActAsync(99, "pause"));
    }

    [Fact]
    public async Task Retiming_by_chat_recalculates_the_schedule_and_the_time_zone_can_be_read_and_set()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(Start));
        await f.TelegramSays("remind me every day at 8 PM to stretch");

        await f.TelegramSays("change reminder 1 to every day at 9 AM");
        Assert.Equal(new TimeSpan(9, 0, 0), f.Scheduler!.Find(1)!.Definition.TimeOfDay);

        await f.TelegramSays("what time zone");
        Assert.Contains("UTC", f.LastTelegramText);
        // Changing the zone is a configuration change: it asks first (denied here), so it is unchanged.
        f.Authority!.Raised += raised => f.Authority.Decide(raised.Id, false);
        await f.TelegramSays("set timezone to Eastern Standard Time");
        Assert.Equal("UTC", f.Scheduler.TimeZoneId);
    }

    [Fact]
    public void The_scheduling_domain_depends_on_nothing_and_cannot_reach_capabilities()
    {
        var references = typeof(Jarvis.Scheduling.SchedulerService).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(references, n => n.StartsWith("Jarvis.", StringComparison.Ordinal));
        Assert.DoesNotContain(references, n => n.Contains("Sqlite", StringComparison.Ordinal) || n.Contains("Telegram", StringComparison.Ordinal));
    }
    private static TimeProvider GetClock(RuntimeFixture f) => f.Scheduler!.Clock;
}

/// <summary>The scheduled-command handler: outcomes come from the STRUCTURED execution result, never from reply wording.</summary>
public class ScheduledOccurrenceHandlerTests
{
    private sealed class Channel(string name, Func<bool> result) : IReminderChannel
    {
        public int Calls;

        public string Name => name;

        public Task<bool> SendAsync(ReminderNotice notice, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(result());
        }
    }

    private sealed class Progress : IOccurrenceProgress
    {
        public readonly Dictionary<string, string> Delivery = [];
        public bool Waiting;
        public string? Linked;

        public void Started(string? executionRef) => Linked = executionRef;

        public void AwaitingApproval() => Waiting = true;

        void IOccurrenceProgress.Delivery(string channel, string state) => Delivery[channel] = state;
    }

    private sealed class Facts(ExecutionFact fact) : IExecutionFacts
    {
        public string? Asked;

        public ExecutionFact Lookup(string taskId)
        {
            Asked = taskId;
            return fact;
        }
    }

    private static ScheduledTask Task_(ScheduleAction action, string request = "شن مستوى الصوت") => new()
    {
        Id = "t", Ref = 1, Title = "x", Request = request, Action = action, TimeZoneId = "UTC",
        Definition = new ScheduleDefinition(ScheduleKind.Once, DateTimeOffset.UtcNow),
    };

    private static ScheduledOccurrence Occurrence() => new() { Id = "o", TaskId = "t", ScheduledForUtc = DateTimeOffset.UtcNow };

    private static BrainReply Reply(string text, ExecutionDisposition disposition, bool failed = false, bool halted = false, bool? local = null) =>
        new(text, halted, failed, null, 1) { LocalToolSucceeded = local, Execution = new ExecutionOutcome(disposition, "task-1") };

    private static ScheduledOccurrenceHandler HandlerReturning(BrainReply reply, IExecutionFacts? facts = null) =>
        new([], (_, _, _) => Task.FromResult(reply), null, null, facts);

    // ------------------------------------------------------------------ reminders (unchanged behavior)

    [Fact]
    public async Task One_failed_channel_with_one_successful_channel_is_delivered_and_no_channel_repeats()
    {
        var desktop = new Channel("desktop", () => true);
        var telegram = new Channel("telegram", () => false);
        var handler = new ScheduledOccurrenceHandler([desktop, telegram], (_, _, _) => throw new InvalidOperationException(), null);
        var progress = new Progress();

        var first = await handler.HandleAsync(Task_(ScheduleAction.Reminder), Occurrence(), progress, default);
        var again = await handler.HandleAsync(Task_(ScheduleAction.Reminder), Occurrence() with { Delivery = progress.Delivery }, progress, default);

        Assert.Equal(OccurrenceStatus.Delivered, first.Status);
        Assert.Equal(OccurrenceStatus.Delivered, again.Status);
        Assert.Equal(1, desktop.Calls);
        Assert.Equal(2, telegram.Calls);
    }

    [Fact]
    public async Task When_every_channel_is_down_the_outcome_is_a_retry_and_nothing_is_marked_delivered()
    {
        var handler = new ScheduledOccurrenceHandler(
            [new Channel("desktop", () => false), new Channel("telegram", () => false)], (_, _, _) => throw new InvalidOperationException(), null);
        var progress = new Progress();

        var outcome = await handler.HandleAsync(Task_(ScheduleAction.Reminder), Occurrence(), progress, default);

        Assert.Equal(OccurrenceStatus.RetryWait, outcome.Status);
        Assert.All(progress.Delivery.Values, v => Assert.Equal("failed", v));
    }

    // ------------------------------------------------------------------ structured classification (text independence)

    [Theory]
    [InlineData("The outcome of this action is UNKNOWN: it may or may not have happened.", ExecutionDisposition.Succeeded, OccurrenceStatus.Succeeded)]
    [InlineData("تمام، نجحت العملية بالكامل", ExecutionDisposition.UnknownOutcome, OccurrenceStatus.UnknownOutcome)]
    [InlineData("Done. Success!", ExecutionDisposition.UnknownOutcome, OccurrenceStatus.UnknownOutcome)]
    [InlineData("النتيجة غير معروفة وقد لا تكون حدثت", ExecutionDisposition.Succeeded, OccurrenceStatus.Succeeded)]
    [InlineData("done", ExecutionDisposition.UnavailableBeforeExecution, OccurrenceStatus.RetryWait)]
    [InlineData("outcome UNKNOWN", ExecutionDisposition.PolicyDenied, OccurrenceStatus.Failed)]
    [InlineData("anything", ExecutionDisposition.KnownFailure, OccurrenceStatus.Failed)]
    [InlineData("anything", ExecutionDisposition.Cancelled, OccurrenceStatus.Failed)]
    [InlineData("anything", ExecutionDisposition.AwaitingApproval, OccurrenceStatus.AwaitingApproval)]
    public async Task The_occurrence_outcome_follows_the_structured_disposition_whatever_the_reply_says(
        string text, ExecutionDisposition disposition, OccurrenceStatus expected)
    {
        var outcome = await HandlerReturning(Reply(text, disposition)).HandleAsync(Task_(ScheduleAction.Command), Occurrence(), new Progress(), default);

        Assert.True(expected == outcome.Status, $"{outcome.Status}: {outcome.Detail}");
    }

    [Fact]
    public async Task Unavailable_before_execution_and_unknown_outcome_are_structurally_different()
    {
        var unavailable = await HandlerReturning(Reply("x", ExecutionDisposition.UnavailableBeforeExecution)).HandleAsync(Task_(ScheduleAction.Command), Occurrence(), new Progress(), default);
        var unknown = await HandlerReturning(Reply("x", ExecutionDisposition.UnknownOutcome)).HandleAsync(Task_(ScheduleAction.Command), Occurrence(), new Progress(), default);

        Assert.Equal(OccurrenceStatus.RetryWait, unavailable.Status);
        Assert.Equal(OccurrenceStatus.UnknownOutcome, unknown.Status);
        Assert.NotEqual(unavailable.Status, unknown.Status);
    }

    [Theory]
    [InlineData(false, false, null, OccurrenceStatus.Succeeded)]
    [InlineData(true, false, null, OccurrenceStatus.Failed)]
    [InlineData(false, true, null, OccurrenceStatus.Failed)]
    [InlineData(false, false, false, OccurrenceStatus.Failed)]
    public async Task A_plain_answer_with_no_protected_execution_is_decided_by_the_commands_own_status(
        bool failed, bool halted, bool? local, OccurrenceStatus expected)
    {
        var outcome = await HandlerReturning(Reply("UNKNOWN may or may not", ExecutionDisposition.NotApplicable, failed, halted, local))
            .HandleAsync(Task_(ScheduleAction.Command), Occurrence(), new Progress(), default);

        Assert.Equal(expected, outcome.Status);
    }

    [Fact]
    public async Task A_command_no_longer_understood_locally_fails_instead_of_going_to_the_model()
    {
        var ran = false;
        var handler = new ScheduledOccurrenceHandler([], (_, _, _) =>
        {
            ran = true;
            return Task.FromResult(new BrainReply("x", false, false, null, 0));
        }, null);

        var outcome = await handler.HandleAsync(Task_(ScheduleAction.Command, "اشرح لي الفرق بين RAM و ROM"), Occurrence(), new Progress(), default);

        Assert.Equal(OccurrenceStatus.Failed, outcome.Status);
        Assert.False(ran);
    }

    // ------------------------------------------------------------------ durable linkage and recovery decisions

    [Fact]
    public async Task The_trace_links_the_occurrence_to_the_task_before_the_capability_can_run()
    {
        var progress = new Progress();
        var handler = new ScheduledOccurrenceHandler([], (_, trace, _) =>
        {
            trace.ToolInvoking("memory_forget");
            Assert.Equal("tool:memory_forget", progress.Linked);
            trace.TaskCreated("task-77");
            Assert.Equal("task-77", progress.Linked);
            return Task.FromResult(Reply("ok", ExecutionDisposition.Succeeded));
        }, null);

        await handler.HandleAsync(Task_(ScheduleAction.Command), Occurrence(), progress, default);

        Assert.Equal("task-77", progress.Linked);
    }

    [Fact]
    public async Task Recovery_with_no_linkage_means_nothing_was_invoked_and_dispatching_again_is_safe()
    {
        var verdict = await HandlerReturning(Reply("x", ExecutionDisposition.Succeeded), new Facts(ExecutionFact.Succeeded))
            .ReconcileAsync(Task_(ScheduleAction.Command), Occurrence(), default);

        Assert.Equal(ReconciliationKind.NotInvoked, verdict.Kind);
    }

    [Fact]
    public async Task Recovery_after_a_non_task_tool_was_invoked_without_a_result_is_unknown_and_never_replayed()
    {
        var verdict = await HandlerReturning(Reply("x", ExecutionDisposition.Succeeded), new Facts(ExecutionFact.Succeeded))
            .ReconcileAsync(Task_(ScheduleAction.Command), Occurrence() with { ExecutionRef = "tool:memory_forget" }, default);

        Assert.Equal(ReconciliationKind.Unknown, verdict.Kind);
    }

    [Theory]
    [InlineData(ExecutionFact.NotInvoked, ReconciliationKind.NotInvoked)]
    [InlineData(ExecutionFact.Succeeded, ReconciliationKind.Decided)]
    [InlineData(ExecutionFact.KnownFailure, ReconciliationKind.Decided)]
    [InlineData(ExecutionFact.UnknownOutcome, ReconciliationKind.Unknown)]
    public async Task Recovery_consults_the_execution_record_of_the_linked_task(ExecutionFact fact, ReconciliationKind expected)
    {
        var facts = new Facts(fact);

        var verdict = await HandlerReturning(Reply("x", ExecutionDisposition.Succeeded), facts)
            .ReconcileAsync(Task_(ScheduleAction.Command), Occurrence() with { ExecutionRef = "task-9" }, default);

        Assert.Equal(expected, verdict.Kind);
        Assert.Equal("task-9", facts.Asked);
    }
}