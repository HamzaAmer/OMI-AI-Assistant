namespace Omi.Scheduling;

/// <summary>
/// One event of the owner's own calendar (Google Calendar), as proactivity needs it: what, when, and whether it lasts all day. The title
/// is text from the calendar: it is shown, never interpreted.
/// </summary>
public sealed record CalendarEvent(string Id, string Title, DateTimeOffset StartUtc, bool AllDay);

/// <summary>
/// The owner's calendar, read-only, for the morning brief and the heads-up before appointments. An implementation that cannot reach
/// the calendar (not connected, offline) returns an empty list or throws; proactivity then works with the reminders alone.
/// </summary>
public interface ICalendarFeed
{
    /// <summary>Events that start in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>), plus all-day events on those days, soonest first.</summary>
    Task<IReadOnlyList<CalendarEvent>> EventsAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken);
}
