namespace Jarvis.Scheduling;

/// <summary>Pure recurrence arithmetic: the next instant a definition fires after a given instant, in a real time zone (DST-aware).</summary>
public static class Recurrence
{
    /// <summary>The next occurrence strictly after <paramref name="afterUtc"/>, or null if there is none (a past one-time schedule, or past its end).</summary>
    public static DateTimeOffset? NextAfter(ScheduleDefinition definition, TimeZoneInfo zone, DateTimeOffset afterUtc)
    {
        DateTimeOffset? next = definition.Kind switch
        {
            ScheduleKind.Once => definition.AtUtc is { } at && at > afterUtc ? at : null,
            ScheduleKind.Interval => NextInterval(definition, afterUtc),
            ScheduleKind.Daily => NextLocal(definition, zone, afterUtc, WeekDays.Sunday | WeekDays.Monday | WeekDays.Tuesday | WeekDays.Wednesday | WeekDays.Thursday | WeekDays.Friday | WeekDays.Saturday),
            ScheduleKind.Weekly => definition.Days == WeekDays.None ? null : NextLocal(definition, zone, afterUtc, definition.Days),
            _ => null,
        };
        return next is { } value && definition.EndUtc is { } end && value > end ? null : next;
    }

    /// <summary>All occurrences in (afterUtc, upToUtc], bounded by <paramref name="limit"/>. Used for misfire counting.</summary>
    public static IReadOnlyList<DateTimeOffset> Between(ScheduleDefinition definition, TimeZoneInfo zone, DateTimeOffset afterUtc, DateTimeOffset upToUtc, int limit = 2_000)
    {
        var list = new List<DateTimeOffset>();
        var cursor = afterUtc;
        while (list.Count < limit && NextAfter(definition, zone, cursor) is { } next && next <= upToUtc)
        {
            list.Add(next);
            cursor = next;
        }

        return list;
    }

    private static DateTimeOffset? NextInterval(ScheduleDefinition d, DateTimeOffset after)
    {
        if (d.IntervalMinutes <= 0)
        {
            return null;
        }

        var start = d.AtUtc ?? after;
        if (after < start)
        {
            return start;
        }

        var step = TimeSpan.FromMinutes(d.IntervalMinutes);
        var elapsed = after - start;
        var steps = (long)(elapsed / step) + 1;
        return start + step * steps;
    }

    private static DateTimeOffset? NextLocal(ScheduleDefinition d, TimeZoneInfo zone, DateTimeOffset afterUtc, WeekDays days)
    {
        var local = TimeZoneInfo.ConvertTime(afterUtc, zone).DateTime;
        var date = local.Date;
        // A week plus the days a daylight-saving change can shift is always enough to find the next matching day.
        for (var offset = 0; offset <= 9; offset++)
        {
            var day = date.AddDays(offset);
            if (!days.HasFlag(ToFlag(day.DayOfWeek)))
            {
                continue;
            }

            var candidate = ToUtc(day + d.TimeOfDay, zone);
            if (candidate > afterUtc)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// A local wall-clock time as an instant. A time that does not exist (spring forward) moves to the first valid time after the gap;
    /// a time that happens twice (fall back) means its first occurrence.
    /// </summary>
    public static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var guard = 0;
        while (zone.IsInvalidTime(local) && guard++ < 4)
        {
            local = local.AddMinutes(30);
        }

        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    public static WeekDays ToFlag(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => WeekDays.Sunday,
        DayOfWeek.Monday => WeekDays.Monday,
        DayOfWeek.Tuesday => WeekDays.Tuesday,
        DayOfWeek.Wednesday => WeekDays.Wednesday,
        DayOfWeek.Thursday => WeekDays.Thursday,
        DayOfWeek.Friday => WeekDays.Friday,
        _ => WeekDays.Saturday,
    };

    public static TimeZoneInfo ResolveZone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception failure) when (failure is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                // Fall through to the machine's zone.
            }
        }

        return TimeZoneInfo.Local;
    }
}