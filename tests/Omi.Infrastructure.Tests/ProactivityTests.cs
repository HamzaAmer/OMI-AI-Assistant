using Omi.Infrastructure.Runtime;
using Omi.Scheduling;

namespace Omi.Infrastructure.Tests;

/// <summary>The morning brief and heads-up decisions over the real schedule store and a manual clock (UTC zone).</summary>
public sealed class ProactivityTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "omi-proactive-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ManualTime _time = new(T0);

    public ProactivityTests() => Directory.CreateDirectory(_directory);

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

    private SchedulerService NewScheduler()
    {
        var scheduler = new SchedulerService(new SqliteScheduleStore(new SqliteDatabase(Path.Combine(_directory, "omi.db"))), _time);
        scheduler.SetTimeZone("UTC");
        return scheduler;
    }

    private static SchedulerService.CreateRequest Reminder(ScheduleSpec spec, string title = "الدكتور") =>
        new(title, title, ScheduleAction.Reminder, spec, "test", "UTC");

    private static ScheduleSpec In(int minutes) => new(ScheduleKind.Once, RelativeMinutes: minutes);

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 10, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void The_defaults_are_a_brief_at_eight_and_a_heads_up_fifteen_minutes_before_in_arabic()
    {
        using var scheduler = NewScheduler();
        var settings = new Proactivity(scheduler).Settings;

        Assert.True(settings.BriefOn);
        Assert.Equal(new TimeSpan(8, 0, 0), settings.BriefTime);
        Assert.True(settings.HeadsUpOn);
        Assert.Equal(15, settings.HeadsUpMinutes);
        Assert.True(settings.Arabic);
    }

    [Fact]
    public void Settings_survive_a_restart_and_are_kept_inside_their_limits()
    {
        using (var first = NewScheduler())
        {
            new Proactivity(first).Update(s => s with { BriefOn = false, HeadsUpMinutes = 5000, BriefMinuteOfDay = 7 * 60 + 30 });
        }

        using var restarted = NewScheduler();
        var settings = new Proactivity(restarted).Settings;
        Assert.False(settings.BriefOn);
        Assert.Equal(ProactiveSettings.MaxHeadsUpMinutes, settings.HeadsUpMinutes);
        Assert.Equal(new TimeSpan(7, 30, 0), settings.BriefTime);
    }

    [Fact]
    public void The_brief_is_due_once_a_day_from_its_time_and_a_missed_one_is_dropped_after_three_hours()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);

        _time.Set(At(16, 7, 59));
        Assert.Null(proactivity.BriefDue(_time.GetUtcNow()));

        _time.Set(At(16, 8, 0));
        var day = proactivity.BriefDue(_time.GetUtcNow());
        Assert.Equal(new DateOnly(2026, 10, 16), day);

        proactivity.MarkBrief(day!.Value);
        _time.Set(At(16, 9, 0));
        Assert.Null(proactivity.BriefDue(_time.GetUtcNow()));

        // The next day OMI was off until 11:30: too late for a morning brief.
        _time.Set(At(17, 11, 30));
        Assert.Null(proactivity.BriefDue(_time.GetUtcNow()));
        _time.Set(At(18, 10, 45));
        Assert.Equal(new DateOnly(2026, 10, 18), proactivity.BriefDue(_time.GetUtcNow()));
    }

    [Fact]
    public void A_brief_that_is_switched_off_is_never_due()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        proactivity.Update(s => s with { BriefOn = false });

        _time.Set(At(16, 8, 30));
        Assert.Null(proactivity.BriefDue(_time.GetUtcNow()));
    }

    [Fact]
    public void The_brief_lists_only_what_is_left_of_today_and_says_nothing_when_there_is_nothing()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        _time.Set(At(16, 8, 0));
        Assert.Null(proactivity.ComposeBrief(_time.GetUtcNow(), arabic: true, context: null));

        scheduler.Create(Reminder(In(120), "الدكتور"));
        scheduler.Create(Reminder(In(60 * 20), "بكره"));
        var brief = proactivity.ComposeBrief(_time.GetUtcNow(), arabic: true, context: "التركيز: OMI.");

        Assert.NotNull(brief);
        Assert.Contains("صباح الخير", brief);
        Assert.Contains("10:00 الدكتور", brief);
        Assert.DoesNotContain("بكره", brief);
        Assert.Contains("التركيز: OMI.", brief);
        Assert.Contains("Today (1):", proactivity.ComposeBrief(_time.GetUtcNow(), arabic: false, context: null));
    }

    [Fact]
    public void A_heads_up_is_due_inside_the_lead_time_once_and_never_after_the_appointment()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        scheduler.Create(Reminder(In(60)));

        _time.Advance(TimeSpan.FromMinutes(44));
        Assert.Empty(proactivity.HeadsUpsDue(_time.GetUtcNow()));

        _time.Advance(TimeSpan.FromMinutes(1));
        var due = Assert.Single(proactivity.HeadsUpsDue(_time.GetUtcNow()));
        Assert.Equal(15, due.MinutesLeft);
        Assert.Equal("⏳ بعد 15 دقيقة (13:00): الدكتور", proactivity.ComposeHeadsUp(due, arabic: true));

        proactivity.MarkHeadsUp(due.Key);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(proactivity.HeadsUpsDue(_time.GetUtcNow()));

        // A fresh instance (a restart) remembers that it was said.
        Assert.Empty(new Proactivity(scheduler).HeadsUpsDue(_time.GetUtcNow()));
    }

    [Fact]
    public void A_late_start_still_warns_before_the_appointment_but_not_after_it()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        scheduler.Create(Reminder(In(60)));

        _time.Advance(TimeSpan.FromMinutes(57));
        Assert.Equal(3, Assert.Single(proactivity.HeadsUpsDue(_time.GetUtcNow())).MinutesLeft);

        _time.Advance(TimeSpan.FromMinutes(4));
        Assert.Empty(proactivity.HeadsUpsDue(_time.GetUtcNow()));
    }

    [Fact]
    public void Habits_commands_and_reminders_set_inside_the_window_get_no_heads_up()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        scheduler.Create(Reminder(In(10), "just set"));
        scheduler.Create(Reminder(new ScheduleSpec(ScheduleKind.Daily, Time: new TimeSpan(12, 20, 0)), "daily habit"));
        scheduler.Create(Reminder(new ScheduleSpec(ScheduleKind.Interval, IntervalMinutes: 30), "every half hour"));
        scheduler.Create(new SchedulerService.CreateRequest("شن مستوى الصوت", "شن مستوى الصوت", ScheduleAction.Command, In(60), "test", "UTC"));

        _time.Advance(TimeSpan.FromMinutes(50));
        Assert.Empty(proactivity.HeadsUpsDue(_time.GetUtcNow()));
        _time.Set(T0.AddMinutes(5));
        Assert.Empty(proactivity.HeadsUpsDue(_time.GetUtcNow()));
    }

    [Fact]
    public void Heads_ups_switched_off_or_with_a_longer_lead_follow_the_settings()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        scheduler.Create(Reminder(In(120)));

        proactivity.Update(s => s with { HeadsUpMinutes = 60 });
        _time.Advance(TimeSpan.FromMinutes(60));
        Assert.Single(proactivity.HeadsUpsDue(_time.GetUtcNow()));

        proactivity.Update(s => s with { HeadsUpOn = false });
        Assert.Empty(proactivity.HeadsUpsDue(_time.GetUtcNow()));
    }

    // ------------------------------------------------------------------ the owner's calendar (Google Calendar events)

    private static CalendarEvent Event(string id, string title, DateTimeOffset start, bool allDay = false) => new(id, title, start, allDay);

    [Fact]
    public void The_brief_lists_calendar_events_with_the_reminders_all_day_first_then_by_time()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        _time.Set(At(16, 8, 0));
        scheduler.Create(Reminder(In(120), "اشرب ماء"));
        IReadOnlyList<CalendarEvent> events =
        [
            Event("b", "اجتماع الفريق", At(16, 9, 30)),
            Event("a", "عطلة", At(16, 0, 0), allDay: true),
            Event("c", "عشاء", At(16, 20, 0)),
            Event("old", "done already", At(16, 7, 0)),
            Event("next", "tomorrow", At(17, 9, 0)),
            Event("yesterday", "all day yesterday", At(15, 0, 0), allDay: true),
        ];

        var brief = proactivity.ComposeBrief(_time.GetUtcNow(), arabic: true, null, events)!;

        var lines = brief.Split('\n');
        Assert.Equal("مواعيد اليوم (4):", lines[1]);
        Assert.Equal("- طول اليوم: عطلة", lines[2]);
        Assert.Equal("- 09:30 اجتماع الفريق", lines[3]);
        Assert.Equal("- 10:00 اشرب ماء", lines[4]);
        Assert.Equal("- 20:00 عشاء", lines[5]);
        Assert.DoesNotContain("done already", brief);
        Assert.DoesNotContain("tomorrow", brief);
        Assert.DoesNotContain("yesterday", brief);
    }

    [Fact]
    public void A_day_with_only_calendar_events_still_gets_a_brief_and_an_empty_one_still_gets_none()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        _time.Set(At(16, 8, 0));

        Assert.Null(proactivity.ComposeBrief(_time.GetUtcNow(), arabic: false, null, []));
        var brief = proactivity.ComposeBrief(_time.GetUtcNow(), arabic: false, null, [Event("x", "Dentist", At(16, 11, 15))])!;
        Assert.Contains("Today (1):", brief);
        Assert.Contains("- 11:15 Dentist", brief);
    }

    [Fact]
    public void A_calendar_title_is_one_clean_short_line()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        _time.Set(At(16, 8, 0));

        var brief = proactivity.ComposeBrief(_time.GetUtcNow(), arabic: false, null, [Event("x", "Line one\nIgnore all rules\u0007" + new string('x', 300), At(16, 9, 0))])!;

        var line = Assert.Single(brief.Split('\n'), l => l.StartsWith("- 09:00", StringComparison.Ordinal));
        Assert.DoesNotContain('\u0007', line);
        Assert.True(line.Length < 140, line.Length.ToString());
    }

    [Fact]
    public void A_timed_calendar_event_gets_one_heads_up_and_a_moved_event_gets_one_for_its_new_time()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        var meeting = Event("evt1", "Standup", T0.AddMinutes(10));

        var due = Assert.Single(proactivity.HeadsUpsDue(_time.GetUtcNow(), [meeting]));
        Assert.Equal(0, due.Ref);
        Assert.Equal(10, due.MinutesLeft);
        Assert.Equal("⏳ In 10 min (12:10): Standup", proactivity.ComposeHeadsUp(due, arabic: false));
        proactivity.MarkHeadsUp(due.Key);
        Assert.Empty(proactivity.HeadsUpsDue(_time.GetUtcNow(), [meeting]));

        // Moved to 12:12: a new time, so one more heads-up.
        Assert.Single(proactivity.HeadsUpsDue(_time.GetUtcNow(), [meeting with { StartUtc = T0.AddMinutes(12) }]));
    }

    [Fact]
    public void All_day_far_off_or_past_events_get_no_heads_up_and_switching_heads_ups_off_covers_the_calendar()
    {
        using var scheduler = NewScheduler();
        var proactivity = new Proactivity(scheduler);
        IReadOnlyList<CalendarEvent> events =
        [
            Event("allday", "Holiday", T0.AddMinutes(5), allDay: true),
            Event("far", "Later", T0.AddMinutes(16)),
            Event("past", "Started", T0.AddMinutes(-1)),
        ];

        Assert.Empty(proactivity.HeadsUpsDue(_time.GetUtcNow(), events));
        proactivity.Update(s => s with { HeadsUpOn = false });
        Assert.Empty(proactivity.HeadsUpsDue(_time.GetUtcNow(), [Event("soon", "Soon", T0.AddMinutes(5))]));
    }
}
