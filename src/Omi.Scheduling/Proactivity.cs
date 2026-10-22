using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Omi.Scheduling;

/// <summary>
/// The owner's limits for what OMI may say without being asked. Both parts can be switched off, and they only ever TELL the owner
/// something: nothing proactive runs a command, asks for an approval or changes a schedule.
/// </summary>
public sealed record ProactiveSettings(bool BriefOn, int BriefMinuteOfDay, bool HeadsUpOn, int HeadsUpMinutes, bool Arabic)
{
    public const int MinHeadsUpMinutes = 5;
    public const int MaxHeadsUpMinutes = 180;

    /// <summary>A morning brief at 8:00 and a heads-up 15 minutes before an appointment, in Arabic.</summary>
    public static ProactiveSettings Default { get; } = new(true, 8 * 60, true, 15, true);

    public TimeSpan BriefTime => TimeSpan.FromMinutes(BriefMinuteOfDay);

    public TimeSpan HeadsUpLead => TimeSpan.FromMinutes(HeadsUpMinutes);

    /// <summary>The same settings with every value inside its allowed range (stored or typed values are never trusted).</summary>
    public ProactiveSettings Bounded() => this with
    {
        BriefMinuteOfDay = Math.Clamp(BriefMinuteOfDay, 0, 24 * 60 - 1),
        HeadsUpMinutes = Math.Clamp(HeadsUpMinutes, MinHeadsUpMinutes, MaxHeadsUpMinutes),
    };
}

/// <summary>A heads-up that is due now: an appointment is closer than the owner's lead time.</summary>
public sealed record HeadsUp(string Key, int Ref, string Title, DateTimeOffset AtUtc, int MinutesLeft);

/// <summary>
/// Decides when OMI speaks first: the once-a-day morning brief and a heads-up before an appointment. Settings and what was already said
/// are kept in the schedule store, so a restart never repeats a brief or a heads-up. Appointments are reminders and, when the owner
/// connected one, the timed events of their own calendar: a scheduled command is never announced, and a daily or interval reminder is a
/// habit, not an appointment, so it gets no heads-up.
/// </summary>
public sealed class Proactivity(SchedulerService scheduler)
{
    /// <summary>A brief missed because OMI was not running is still sent up to this long after its time; later the day is skipped.</summary>
    public static readonly TimeSpan BriefRelevance = TimeSpan.FromHours(3);

    public const int MaxTodayItems = 8;

    private const string SettingsKey = "proactive.settings";
    private const string BriefDayKey = "proactive.brief_day";
    private const string HeadsUpKey = "proactive.heads_up";
    private const int MaxRememberedHeadsUps = 100;

    private readonly object _gate = new();

    public SchedulerService Scheduler => scheduler;

    // ------------------------------------------------------------------ settings

    public ProactiveSettings Settings
    {
        get
        {
            try
            {
                return scheduler.Store.GetSetting(SettingsKey) is { Length: > 0 } json
                    ? (JsonSerializer.Deserialize<ProactiveSettings>(json) ?? ProactiveSettings.Default).Bounded()
                    : ProactiveSettings.Default;
            }
            catch (JsonException)
            {
                return ProactiveSettings.Default;
            }
        }
    }

    public ProactiveSettings Update(Func<ProactiveSettings, ProactiveSettings> change)
    {
        lock (_gate)
        {
            var updated = change(Settings).Bounded();
            scheduler.Store.SetSetting(SettingsKey, JsonSerializer.Serialize(updated));
            return updated;
        }
    }

    // ------------------------------------------------------------------ the morning brief

    /// <summary>The local day whose brief is due now, or null (switched off, too early, already sent, or no longer relevant).</summary>
    public DateOnly? BriefDue(DateTimeOffset nowUtc)
    {
        var settings = Settings;
        if (!settings.BriefOn)
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(nowUtc, scheduler.Zone);
        var day = DateOnly.FromDateTime(local.DateTime);
        var sinceBrief = local.TimeOfDay - settings.BriefTime;
        if (sinceBrief < TimeSpan.Zero || sinceBrief > BriefRelevance)
        {
            return null;
        }

        return scheduler.Store.GetSetting(BriefDayKey) == Day(day) ? null : day;
    }

    /// <summary>Records that the brief of <paramref name="day"/> is done (sent, or skipped because there was nothing to say).</summary>
    public void MarkBrief(DateOnly day) => scheduler.Store.SetSetting(BriefDayKey, Day(day));

    /// <summary>Active reminders and commands still ahead today (local day), soonest first.</summary>
    public IReadOnlyList<ScheduledTask> Today(DateTimeOffset nowUtc)
    {
        var zone = scheduler.Zone;
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone);
        var tomorrow = local.Date.AddDays(1);
        var midnight = new DateTimeOffset(tomorrow, zone.GetUtcOffset(tomorrow));
        return [.. scheduler.List(includeFinished: false)
            .Where(t => t.Status == ScheduleStatus.Active && t.NextOccurrenceUtc is { } next && next >= nowUtc && next < midnight)
            .OrderBy(t => t.NextOccurrenceUtc)
            .Take(MaxTodayItems)];
    }

    /// <summary>
    /// The owner's calendar events still ahead today (local day): all-day events of today first, then timed events from now to midnight,
    /// soonest first.
    /// </summary>
    public IReadOnlyList<CalendarEvent> TodayEvents(DateTimeOffset nowUtc, IReadOnlyList<CalendarEvent>? events)
    {
        if (events is not { Count: > 0 })
        {
            return [];
        }

        var zone = scheduler.Zone;
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone);
        var today = DateOnly.FromDateTime(local.DateTime);
        var tomorrow = local.Date.AddDays(1);
        var midnight = new DateTimeOffset(tomorrow, zone.GetUtcOffset(tomorrow));
        return [.. events
            .Where(e => e.AllDay
                ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e.StartUtc, zone).DateTime) == today
                : e.StartUtc >= nowUtc && e.StartUtc < midnight)
            .OrderBy(e => e.AllDay ? 0 : 1).ThenBy(e => e.StartUtc)];
    }

    /// <summary>
    /// The brief text, or null when there is nothing to say (no appointment today and no working context): OMI does not message the
    /// owner just to say that. <paramref name="context"/> is the personal agent's lines (focus, goals, follow-ups), already worded;
    /// <paramref name="events"/> is the owner's calendar (null or empty when it is not connected), listed with the reminders.
    /// </summary>
    public string? ComposeBrief(DateTimeOffset nowUtc, bool arabic, string? context, IReadOnlyList<CalendarEvent>? events = null)
    {
        var lines = new List<(int Order, DateTimeOffset At, string Line)>();
        foreach (var task in Today(nowUtc))
        {
            var command = task.Action == ScheduleAction.Command ? (arabic ? " (أمر مجدول)" : " (scheduled command)") : string.Empty;
            lines.Add((1, task.NextOccurrenceUtc!.Value, $"- {LocalClock(task.NextOccurrenceUtc!.Value)} {task.Title}{command}"));
        }

        foreach (var item in TodayEvents(nowUtc, events))
        {
            lines.Add(item.AllDay
                ? (0, item.StartUtc, $"- {(arabic ? "طول اليوم" : "All day")}: {EventTitle(item)}")
                : (1, item.StartUtc, $"- {LocalClock(item.StartUtc)} {EventTitle(item)}"));
        }

        if (lines.Count == 0 && string.IsNullOrWhiteSpace(context))
        {
            return null;
        }

        var text = new StringBuilder(arabic ? "☀️ صباح الخير. ملخص اليوم:" : "☀️ Good morning. Your day:");
        if (lines.Count == 0)
        {
            text.Append('\n').Append(arabic ? "ما عندك مواعيد اليوم." : "No appointments today.");
        }
        else
        {
            var shown = lines.OrderBy(l => l.Order).ThenBy(l => l.At).Take(MaxTodayItems).ToList();
            text.Append('\n').Append(arabic ? $"مواعيد اليوم ({shown.Count}):" : $"Today ({shown.Count}):");
            foreach (var (_, _, line) in shown)
            {
                text.Append('\n').Append(line);
            }
        }

        if (!string.IsNullOrWhiteSpace(context))
        {
            text.Append('\n').Append(context.Trim());
        }

        return text.ToString();
    }

    // ------------------------------------------------------------------ heads-up before an appointment

    /// <summary>
    /// Appointments closer than the lead time that have not been announced. A reminder the owner created or changed after its window
    /// opened gets none (they just looked at it), and one whose time has passed gets none (the reminder itself says it). A timed event
    /// of the owner's calendar (<paramref name="events"/>) counts as an appointment too; an all-day event gets no heads-up.
    /// </summary>
    public IReadOnlyList<HeadsUp> HeadsUpsDue(DateTimeOffset nowUtc, IReadOnlyList<CalendarEvent>? events = null)
    {
        var settings = Settings;
        if (!settings.HeadsUpOn)
        {
            return [];
        }

        var sent = SentHeadsUps();
        var due = new List<HeadsUp>();
        foreach (var task in scheduler.List(includeFinished: false))
        {
            if (task.Status != ScheduleStatus.Active || task.Action != ScheduleAction.Reminder
                || task.Definition.Kind is not (ScheduleKind.Once or ScheduleKind.Weekly) || task.NextOccurrenceUtc is not { } at)
            {
                continue;
            }

            var left = at - nowUtc;
            if (left <= TimeSpan.Zero || left > settings.HeadsUpLead || task.UpdatedAtUtc > at - settings.HeadsUpLead)
            {
                continue;
            }

            var key = task.Id + "@" + at.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
            if (!sent.Contains(key))
            {
                due.Add(new HeadsUp(key, task.Ref, task.Title, at, (int)Math.Ceiling(left.TotalMinutes)));
            }
        }

        foreach (var item in events ?? [])
        {
            var left = item.StartUtc - nowUtc;
            if (item.AllDay || left <= TimeSpan.Zero || left > settings.HeadsUpLead)
            {
                continue;
            }

            // The start time is part of the key: an event moved to a new time is announced again for its new time.
            var key = "cal:" + item.Id + "@" + item.StartUtc.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
            if (!sent.Contains(key))
            {
                due.Add(new HeadsUp(key, 0, EventTitle(item), item.StartUtc, (int)Math.Ceiling(left.TotalMinutes)));
            }
        }

        return [.. due.OrderBy(h => h.AtUtc)];
    }

    public void MarkHeadsUp(string key)
    {
        lock (_gate)
        {
            var sent = SentHeadsUpList();
            if (sent.Contains(key))
            {
                return;
            }

            sent.Add(key);
            if (sent.Count > MaxRememberedHeadsUps)
            {
                sent.RemoveRange(0, sent.Count - MaxRememberedHeadsUps);
            }

            scheduler.Store.SetSetting(HeadsUpKey, JsonSerializer.Serialize(sent));
        }
    }

    public string ComposeHeadsUp(HeadsUp item, bool arabic) => arabic
        ? $"⏳ بعد {item.MinutesLeft} دقيقة ({LocalClock(item.AtUtc)}): {item.Title}"
        : $"⏳ In {item.MinutesLeft} min ({LocalClock(item.AtUtc)}): {item.Title}";

    // ------------------------------------------------------------------ owner-facing description of the settings

    public string Describe(bool arabic)
    {
        var s = Settings;
        var clock = $"{s.BriefTime.Hours}:{s.BriefTime.Minutes:00}";
        if (arabic)
        {
            return (s.BriefOn ? $"ملخص الصباح: شغال، الساعة {clock}." : "ملخص الصباح: موقوف.")
                + "\n" + (s.HeadsUpOn ? $"التنبيه قبل المواعيد: شغال، قبل {s.HeadsUpMinutes} دقيقة." : "التنبيه قبل المواعيد: موقوف.");
        }

        return (s.BriefOn ? $"Morning brief: on, at {clock}." : "Morning brief: off.")
            + "\n" + (s.HeadsUpOn ? $"Heads-up before appointments: on, {s.HeadsUpMinutes} minutes before." : "Heads-up before appointments: off.");
    }

    private HashSet<string> SentHeadsUps() => new(SentHeadsUpList(), StringComparer.Ordinal);

    private List<string> SentHeadsUpList()
    {
        try
        {
            return scheduler.Store.GetSetting(HeadsUpKey) is { Length: > 0 } json ? JsonSerializer.Deserialize<List<string>>(json) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // A calendar title is someone else's text (an invitation): one short line, no control characters.
    private static string EventTitle(CalendarEvent item)
    {
        var title = new string([.. item.Title.Select(c => char.IsControl(c) ? ' ' : c)]).Trim();
        title = title.Length == 0 ? "(no title)" : title;
        return title.Length > 120 ? title[..120] + "…" : title;
    }

    private string LocalClock(DateTimeOffset utc) =>
        TimeZoneInfo.ConvertTime(utc, scheduler.Zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
