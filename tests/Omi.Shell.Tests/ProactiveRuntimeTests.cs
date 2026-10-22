using Omi.Scheduling;

namespace Omi.Shell.Tests;

/// <summary>
/// The morning brief and the heads-up before appointments through the real runtime pieces (Telegram transport, local router, durable
/// scheduler, personal agent) with a manual clock. The loop is ticked by hand, so nothing depends on timing.
/// </summary>
[Collection("LatencySensitive")]
public class ProactiveRuntimeTests
{
    [Fact]
    public async Task The_owner_sets_the_heads_up_by_telegram_and_gets_it_once_before_the_appointment()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        f.StartRuntime(scheduleTime: clock);

        await f.TelegramSays("نبهني قبل المواعيد بـ 30 دقيقة");
        Assert.Contains("قبل 30 دقيقة", f.LastTelegramText);
        Assert.Empty(f.Scheduler!.List(includeFinished: true));

        await f.TelegramSays("ذكرني بعد ساعة موعد الدكتور");
        clock.Advance(TimeSpan.FromMinutes(31));
        await f.Proactive!.TickAsync();
        await f.Proactive.TickAsync();

        var headsUp = Assert.Single(f.Api.Sent, m => m.Text.StartsWith("⏳", StringComparison.Ordinal));
        Assert.Contains("بعد 29 دقيقة (13:00)", headsUp.Text);
        Assert.Contains("الدكتور", headsUp.Text);
        Assert.Empty(f.Executed);
    }

    [Fact]
    public async Task The_morning_brief_is_sent_once_with_the_day_and_can_be_switched_off()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(new DateTimeOffset(2026, 10, 16, 7, 0, 0, TimeSpan.Zero));
        f.StartRuntime(scheduleTime: clock);
        await f.TelegramSays("ذكرني بعد 3 ساعات اتصل بالبنك");

        clock.Advance(TimeSpan.FromHours(1));
        await f.Proactive!.TickAsync();
        await f.Proactive.TickAsync();

        var brief = Assert.Single(f.Api.Sent, m => m.Text.StartsWith("☀️", StringComparison.Ordinal));
        Assert.Contains("10:00 اتصل بالبنك", brief.Text);

        await f.TelegramSays("وقف ملخص الصباح");
        Assert.Contains("ملخص الصباح: موقوف", f.LastTelegramText);
        clock.Advance(TimeSpan.FromDays(1));
        await f.Proactive.TickAsync();
        Assert.Single(f.Api.Sent, m => m.Text.StartsWith("☀️", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_brief_can_be_asked_for_and_says_so_when_the_day_is_empty()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(new DateTimeOffset(2026, 10, 16, 9, 0, 0, TimeSpan.Zero)));

        await f.TelegramSays("ملخص الصباح");
        Assert.Contains("ما عندك مواعيد اليوم", f.LastTelegramText);

        await f.TelegramSays("ذكرني بعد ساعتين اجتماع الفريق");
        await f.TelegramSays("ملخص الصباح");
        Assert.Contains("11:00 اجتماع الفريق", f.LastTelegramText);
        Assert.DoesNotContain("from model", f.LastTelegramText);
    }

    [Fact]
    public async Task A_brief_that_reached_no_channel_is_tried_again_on_the_next_tick()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(new DateTimeOffset(2026, 10, 16, 7, 0, 0, TimeSpan.Zero));
        f.StartRuntime(scheduleTime: clock);
        await f.TelegramSays("ذكرني بعد 3 ساعات اتصل بالبنك");
        var proactivity = new Proactivity(f.Scheduler!);
        clock.Advance(TimeSpan.FromHours(1));

        var silent = new Omi.Runtime.ProactiveService(proactivity, null, [new Omi.Runtime.RuntimeNoticeChannel()], clock);
        Assert.Equal(0, await silent.TickAsync());
        Assert.NotNull(proactivity.BriefDue(clock.GetUtcNow()));

        Assert.Equal(1, await f.Proactive!.TickAsync());
        Assert.Null(proactivity.BriefDue(clock.GetUtcNow()));
    }

    // ------------------------------------------------------------------ the owner's Google Calendar (a fake feed)

    private sealed class FakeCalendar : ICalendarFeed
    {
        public List<CalendarEvent> Events { get; } = [];

        public Exception? Fail { get; set; }

        public int Reads;

        public Task<IReadOnlyList<CalendarEvent>> EventsAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Reads);
            return Fail is { } failure ? Task.FromException<IReadOnlyList<CalendarEvent>>(failure) : Task.FromResult<IReadOnlyList<CalendarEvent>>([.. Events]);
        }
    }

    [Fact]
    public async Task A_calendar_event_gets_one_heads_up_on_telegram_and_is_in_the_morning_brief()
    {
        var calendar = new FakeCalendar();
        await using var f = RuntimeFixture.Create();
        f.Calendar = calendar;
        var clock = new TestClock(new DateTimeOffset(2026, 10, 16, 8, 0, 0, TimeSpan.Zero));
        f.StartRuntime(scheduleTime: clock);
        calendar.Events.Add(new CalendarEvent("e1", "اجتماع مع أحمد", new DateTimeOffset(2026, 10, 16, 8, 10, 0, TimeSpan.Zero), false));
        calendar.Events.Add(new CalendarEvent("e2", "عيد ميلاد سارة", new DateTimeOffset(2026, 10, 16, 0, 0, 0, TimeSpan.Zero), true));

        await f.Proactive!.TickAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await f.Proactive.TickAsync();

        var headsUp = Assert.Single(f.Api.Sent, m => m.Text.StartsWith("⏳", StringComparison.Ordinal));
        Assert.Contains("بعد 10 دقيقة (08:10): اجتماع مع أحمد", headsUp.Text);
        var brief = Assert.Single(f.Api.Sent, m => m.Text.StartsWith("☀️", StringComparison.Ordinal));
        Assert.Contains("- طول اليوم: عيد ميلاد سارة", brief.Text);
        Assert.Contains("- 08:10 اجتماع مع أحمد", brief.Text);
        Assert.Empty(f.Executed);
        Assert.Empty(f.Llm.UserTexts);
    }

    [Fact]
    public async Task The_calendar_is_read_every_few_minutes_not_every_tick_and_a_failing_one_never_stops_the_reminders()
    {
        var calendar = new FakeCalendar();
        await using var f = RuntimeFixture.Create();
        f.Calendar = calendar;
        var clock = new TestClock(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        f.StartRuntime(scheduleTime: clock);

        for (var minute = 0; minute < 4; minute++)
        {
            await f.Proactive!.TickAsync();
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(1, calendar.Reads);
        clock.Advance(TimeSpan.FromMinutes(1));
        await f.Proactive!.TickAsync();
        Assert.Equal(2, calendar.Reads);

        calendar.Fail = new HttpRequestException("offline");
        await f.TelegramSays("ذكرني بعد 30 دقيقة اتصل بالبنك");
        clock.Advance(TimeSpan.FromMinutes(20));
        await f.Proactive.TickAsync();

        Assert.Single(f.Api.Sent, m => m.Text.StartsWith("⏳", StringComparison.Ordinal) && m.Text.Contains("اتصل بالبنك", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_brief_asked_for_includes_the_calendar()
    {
        var calendar = new FakeCalendar();
        calendar.Events.Add(new CalendarEvent("e1", "Dentist", new DateTimeOffset(2026, 10, 16, 15, 30, 0, TimeSpan.Zero), false));
        await using var f = RuntimeFixture.Create();
        f.Calendar = calendar;
        f.StartRuntime(scheduleTime: new TestClock(new DateTimeOffset(2026, 10, 16, 9, 0, 0, TimeSpan.Zero)));

        await f.TelegramSays("ملخص الصباح");

        Assert.Contains("15:30 Dentist", f.LastTelegramText);
        Assert.Empty(f.Llm.UserTexts);
    }
}
