using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jarvis.Scheduling;

/// <summary>What a schedule phrase means before it is tied to a clock and a time zone.</summary>
public sealed record ScheduleSpec(
    ScheduleKind Kind,
    int RelativeMinutes = 0,
    int? DayOffset = null,
    int? Month = null,
    int? Day = null,
    TimeSpan? Time = null,
    bool TimeIsBare = false,
    WeekDays Days = WeekDays.None,
    int IntervalMinutes = 0);

public abstract record ScheduleParse
{
    /// <summary>Not a scheduling sentence.</summary>
    public sealed record None : ScheduleParse;

    /// <summary>A schedule: what to do (<see cref="Body"/>), whether the owner asked to be reminded, and when.</summary>
    public sealed record Parsed(ScheduleSpec Spec, string Body, bool RemindVerb) : ScheduleParse;

    /// <summary>A scheduling sentence that is too ambiguous to guess: ask this.</summary>
    public sealed record Clarify(string Arabic, string English) : ScheduleParse;
}

/// <summary>
/// Deterministic, bounded recognition of Arabic (including Libyan forms) and English scheduling sentences: "remind me in 20 minutes
/// to ...", "كل جمعة الساعة 3 مساءً ...". It never guesses an ambiguous time: it asks. It is not a general date parser.
/// </summary>
public static class ScheduleParser
{
    private static readonly Regex RemindVerb = new(@"(?:^|\s)(?:ذكرني|ذكرلي|ذكر لي|نبهني|نبه لي|remind me|remind|ping me)(?=\s|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Relative = new(@"(?:بعد|after|in)\s+(?<n>\d{1,4})\s*(?<u>دقيقه|دقايق|دقائق|دقيقة|minutes?|mins?|ساعه|ساعات|ساعة|hours?|hrs?|يوم|ايام|days?)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex RelativeWord = new(@"(?:بعد|in|after)\s+(?<w>ساعتين|دقيقتين|يومين|ساعه ونص|نص ساعه|نصف ساعه|ربع ساعه|ساعه|ساعة|شويه|شوية|an hour|half an hour|a quarter of an hour|a minute|a day|couple of hours)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Interval = new(@"(?:كل|every)\s+(?<n>\d{1,4})?\s*(?<u>ساعتين|دقيقتين|ساعه|ساعات|ساعة|دقيقه|دقايق|دقائق|دقيقة|hours?|minutes?|mins?)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Daily = new(@"(?:كل يوم(?!\s+(?:ال)?(?:احد|اثنين|اتنين|ثلاثاء|اربعاء|خميس|جمعه|سبت))|every day|daily|يوميا)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex WeeklyAr = new(@"كل\s+(?:يوم\s+)?(?<d>(?:(?:ال)?(?:احد|اثنين|اتنين|ثلاثاء|اربعاء|خميس|جمعه|سبت)\s*(?:و|،|,)?\s*)+)", RegexOptions.CultureInvariant);
    private static readonly Regex WeeklyEn = new(@"every\s+(?<d>(?:(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday)\s*(?:and|,|&)?\s*)+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex DayWord = new(@"(?<![\p{L}])(?<d>بعد بكره|بعد غد|بكره|بكرا|غدوه|غدا|اليوم|الليله|day after tomorrow|tomorrow|today|tonight)(?![\p{L}])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex MonthDay = new(@"(?<![\p{L}])(?:(?<m>january|february|march|april|may|june|july|august|september|october|november|december)\s+(?<d>\d{1,2})(?:st|nd|rd|th)?|(?<d2>\d{1,2})(?:st|nd|rd|th)?\s+(?:of\s+)?(?<m2>january|february|march|april|may|june|july|august|september|october|november|december))(?![\p{L}])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex ClockTime = new(@"(?:(?:ال)?ساعه|at|@)\s*(?<h>\d{1,2})(?:[:.](?<m>\d{2}))?\s*(?<q>و\s*نص|ونص|و\s*ربع|وربع|الا\s*ربع|الا ثلث)?\s*(?<ap>صباحا|ص|مساء|م|am|pm|a\.m\.|p\.m\.)?(?![\p{L}\d])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex EnglishClock = new(@"(?<![\p{L}\d:])(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ap>am|pm|a\.m\.|p\.m\.)(?![\p{L}])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex DayPart = new(@"(?<![\p{L}])(?:في\s+|ف\s*)?(?:ال)?(?<p>صبح|صباح|ظهر|عصر|عشيه|مساء|ليل|morning|afternoon|evening|night)(?![\p{L}])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Connector = new(@"^(?:\s|[،,:\-])*(?:(?:ان|انه|اني|انو|ل|لـ|to|that|about|بـ)\s+)?", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Dictionary<string, int> ArabicDays = new(StringComparer.Ordinal)
    {
        ["احد"] = 1, ["اثنين"] = 2, ["اتنين"] = 2, ["ثلاثاء"] = 4, ["اربعاء"] = 8, ["خميس"] = 16, ["جمعه"] = 32, ["سبت"] = 64,
    };

    private static readonly Dictionary<string, WeekDays> EnglishDays = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sunday"] = WeekDays.Sunday, ["monday"] = WeekDays.Monday, ["tuesday"] = WeekDays.Tuesday, ["wednesday"] = WeekDays.Wednesday,
        ["thursday"] = WeekDays.Thursday, ["friday"] = WeekDays.Friday, ["saturday"] = WeekDays.Saturday,
    };

    /// <summary>The documented default clock time of a part of the day.</summary>
    public static TimeSpan DefaultOf(string part) => part switch
    {
        "صبح" or "صباح" or "morning" => new TimeSpan(8, 0, 0),
        "ظهر" => new TimeSpan(12, 0, 0),
        "عصر" => new TimeSpan(16, 0, 0),
        "afternoon" => new TimeSpan(15, 0, 0),
        "عشيه" or "مساء" or "evening" => new TimeSpan(19, 0, 0),
        _ => new TimeSpan(21, 0, 0),
    };

    /// <summary>Folds Arabic letter variants and digits one character to one character, so indexes match the original text.</summary>
    public static string Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            var c = char.ToLowerInvariant(raw);
            builder.Append(c switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ى' => 'ي',
                'ة' => 'ه',
                'ؤ' => 'و',
                'ئ' => 'ي',
                >= '٠' and <= '٩' => (char)('0' + (c - '٠')),
                >= '۰' and <= '۹' => (char)('0' + (c - '۰')),
                _ => c,
            });
        }

        return builder.ToString();
    }

    public static ScheduleParse Parse(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance) || utterance.Length > 400 || utterance.Contains('\n'))
        {
            return new ScheduleParse.None();
        }

        // Diacritics and tatweel are removed from the original first so folded and original keep the same length.
        var original = new string([.. utterance.Where(c => !((int)c is >= 0x064B and <= 0x065F or 0x0640 or 0x0670))]).Trim();
        var folded = Fold(original);
        var mask = folded.ToCharArray();
        var originalChars = original.ToCharArray();

        Match? Cut(Regex regex)
        {
            var match = regex.Match(new string(mask));
            if (!match.Success)
            {
                return null;
            }

            for (var i = match.Index; i < match.Index + match.Length; i++)
            {
                mask[i] = ' ';
                originalChars[i] = ' ';
            }

            return match;
        }

        // ---- what kind of schedule
        var kind = ScheduleKind.Once;
        var relative = 0;
        var interval = 0;
        var days = WeekDays.None;
        var markers = 0;

        if (Cut(Relative) is { } rel)
        {
            relative = int.Parse(rel.Groups["n"].Value, CultureInfo.InvariantCulture) * UnitMinutes(rel.Groups["u"].Value);
            markers++;
        }
        else if (Cut(RelativeWord) is { } word)
        {
            relative = WordMinutes(word.Groups["w"].Value);
            markers++;
        }
        else if (Cut(WeeklyAr) is { } weeklyAr)
        {
            kind = ScheduleKind.Weekly;
            foreach (var name in Regex.Matches(weeklyAr.Groups["d"].Value, @"(?:ال)?(احد|اثنين|اتنين|ثلاثاء|اربعاء|خميس|جمعه|سبت)").Select(m => m.Groups[1].Value))
            {
                days |= (WeekDays)ArabicDays[name];
            }

            markers++;
        }
        else if (Cut(WeeklyEn) is { } weeklyEn)
        {
            kind = ScheduleKind.Weekly;
            foreach (var name in Regex.Matches(weeklyEn.Groups["d"].Value, @"[a-z]+", RegexOptions.IgnoreCase).Select(m => m.Value))
            {
                if (EnglishDays.TryGetValue(name, out var flag))
                {
                    days |= flag;
                }
            }

            markers++;
        }
        else if (Cut(Interval) is { } every)
        {
            kind = ScheduleKind.Interval;
            var unit = every.Groups["u"].Value;
            var count = every.Groups["n"].Success ? int.Parse(every.Groups["n"].Value, CultureInfo.InvariantCulture) : unit is "ساعتين" ? 2 : unit is "دقيقتين" ? 2 : 1;
            interval = count * UnitMinutes(unit);
            markers++;
        }
        else if (Cut(Daily) is not null)
        {
            kind = ScheduleKind.Daily;
            markers++;
        }

        // ---- when (day, date, clock, part of day)
        int? dayOffset = null;
        int? month = null;
        int? dayOfMonth = null;
        if (Cut(DayWord) is { } dayMatch)
        {
            dayOffset = dayMatch.Groups["d"].Value switch
            {
                "اليوم" or "today" or "الليله" or "tonight" => 0,
                "بعد بكره" or "بعد غد" or "day after tomorrow" => 2,
                _ => 1,
            };
        }

        var tonight = dayOffset is 0 && folded.Contains("الليله", StringComparison.Ordinal) || folded.Contains("tonight", StringComparison.Ordinal);
        if (Cut(MonthDay) is { } date)
        {
            var m = date.Groups["m"].Success ? date.Groups["m"].Value : date.Groups["m2"].Value;
            month = DateTimeFormatInfo.InvariantInfo.MonthNames.ToList().FindIndex(n => n.Equals(m, StringComparison.OrdinalIgnoreCase)) + 1;
            dayOfMonth = int.Parse(date.Groups["d"].Success ? date.Groups["d"].Value : date.Groups["d2"].Value, CultureInfo.InvariantCulture);
            if (dayOfMonth is < 1 or > 31)
            {
                return new ScheduleParse.Clarify("أي تاريخ بالضبط؟", "Which date exactly?");
            }
        }

        TimeSpan? time = null;
        var bare = false;
        string? partWord = null;
        Match? part = null;
        var clock = Cut(ClockTime) ?? Cut(EnglishClock);
        if (clock is not null)
        {
            var hour = int.Parse(clock.Groups["h"].Value, CultureInfo.InvariantCulture);
            var minute = clock.Groups["m"].Success ? int.Parse(clock.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
            var suffix = clock.Groups["q"].Success ? Regex.Replace(clock.Groups["q"].Value, @"\s+", string.Empty) : string.Empty;
            if (suffix is "ونص")
            {
                minute = 30;
            }
            else if (suffix is "وربع")
            {
                minute = 15;
            }
            else if (suffix.StartsWith("الا", StringComparison.Ordinal))
            {
                minute = suffix.EndsWith("ثلث", StringComparison.Ordinal) ? 40 : 45;
                hour = hour == 1 ? 12 : hour - 1;
            }

            if (hour > 24 || minute > 59)
            {
                return new ScheduleParse.Clarify("ما فهمتش الوقت. قوله بصيغة مثل: الساعة 9 صباحاً.", "I did not understand the time. Say it like: at 9 AM.");
            }

            part = Cut(DayPart);
            partWord = part?.Groups["p"].Value ?? (tonight ? "ليل" : null);
            var marker = clock.Groups["ap"].Success ? clock.Groups["ap"].Value : null;
            var pm = marker is not null ? marker is "م" or "مساء" or "pm" or "p.m." : partWord is "عصر" or "عشيه" or "مساء" or "ليل" or "afternoon" or "evening" or "night" ? true : partWord is "صبح" or "صباح" or "morning" ? false : (bool?)null;
            if (marker is null && partWord is "ظهر")
            {
                pm = hour is >= 1 and <= 5 ? true : null;
            }

            if (hour <= 12 && pm is not null)
            {
                hour = pm == true ? (hour % 12) + 12 : hour % 12;
                if (partWord is "ليل" or "night" && hour is 12 or 24)
                {
                    hour = 0;
                }
            }
            else if (hour <= 12 && hour != 0 && marker is null && partWord is null)
            {
                bare = hour is >= 1 and <= 12;
            }

            time = new TimeSpan(hour % 24, minute, 0);
        }
        else
        {
            part = Cut(DayPart);
            if (part is not null)
            {
                time = DefaultOf(part.Groups["p"].Value);
            }
            else if (tonight)
            {
                time = DefaultOf("night");
            }
        }

        // ---- body and verb
        var remaining = new string(originalChars);
        var verb = RemindVerb.Match(remaining);
        var hasVerb = verb.Success;
        if (hasVerb)
        {
            remaining = remaining.Remove(verb.Index, verb.Length).Insert(verb.Index, " ");
        }

        remaining = Regex.Replace(remaining, @"\s+", " ").Trim(' ', '،', ',', '.', '؟', '?', '!', ':', '-');
        remaining = Connector.Replace(remaining, string.Empty).Trim();
        remaining = Regex.Replace(remaining, @"^(?:و|ثم|then|and)\s+", string.Empty, RegexOptions.IgnoreCase).Trim();
        remaining = Regex.Replace(remaining, @"\s+(?:ال|في|ف|at|on|in|by)$", string.Empty, RegexOptions.IgnoreCase).Trim();

        var hasWhen = relative > 0 || kind != ScheduleKind.Once || dayOffset is not null || month is not null || time is not null;
        if (!hasVerb && !hasWhen)
        {
            return new ScheduleParse.None();
        }

        if (!hasVerb)
        {
            // Without "remind me", only an unmistakable schedule marker makes a command a scheduled one: never a bare "today" or "tomorrow".
            var marked = relative > 0 || kind != ScheduleKind.Once || ((dayOffset is not null || month is not null) && time is not null);
            if (!marked || remaining.Length == 0)
            {
                return new ScheduleParse.None();
            }
        }

        if (!hasWhen)
        {
            return new ScheduleParse.Clarify("متى تبغاني نذكرك؟ قول مثلاً: بعد ساعة، أو بكرة الساعة 9 صباحاً.", "When should I remind you? For example: in an hour, or tomorrow at 9 AM.");
        }

        if (kind is ScheduleKind.Daily or ScheduleKind.Weekly && time is null)
        {
            return new ScheduleParse.Clarify("في أي ساعة؟ مثلاً: كل يوم الساعة 8 صباحاً.", "At what time? For example: every day at 8 AM.");
        }

        if (kind is ScheduleKind.Daily or ScheduleKind.Weekly && bare)
        {
            return new ScheduleParse.Clarify("الساعة كم بالضبط، صباحاً ولا مساءً؟", "Do you mean AM or PM?");
        }

        if (kind == ScheduleKind.Once && relative == 0 && time is null)
        {
            return new ScheduleParse.Clarify("في أي ساعة؟ مثلاً: بكرة الساعة 9 صباحاً.", "At what time? For example: tomorrow at 9 AM.");
        }

        if (remaining.Length == 0)
        {
            return new ScheduleParse.Clarify("شن تبغاني نذكرك بيه؟", "What should I remind you about?");
        }

        if (remaining.Length > 200)
        {
            remaining = remaining[..200].TrimEnd();
        }

        var spec = new ScheduleSpec(kind, relative, dayOffset, month, dayOfMonth, time, bare, days, interval);
        return new ScheduleParse.Parsed(spec, remaining, hasVerb);
    }

    private static int UnitMinutes(string unit) => unit switch
    {
        "دقيقه" or "دقايق" or "دقائق" or "دقيقة" or "دقيقتين" or "minute" or "minutes" or "min" or "mins" => 1,
        "ساعه" or "ساعات" or "ساعة" or "ساعتين" or "hour" or "hours" or "hr" or "hrs" => 60,
        _ => 1440,
    };

    private static int WordMinutes(string word) => word.ToLowerInvariant() switch
    {
        "ساعتين" or "couple of hours" => 120,
        "دقيقتين" => 2,
        "يومين" => 2880,
        "ساعه ونص" => 90,
        "نص ساعه" or "نصف ساعه" or "half an hour" => 30,
        "ربع ساعه" or "a quarter of an hour" => 15,
        "ساعه" or "ساعة" or "an hour" => 60,
        "شويه" or "شوية" => 10,
        "a minute" => 1,
        _ => 1440,
    };
}

/// <summary>Turns a spec into a concrete definition for a clock and zone, and describes a schedule back to the owner in plain words.</summary>
public static class ScheduleResolver
{
    public sealed record Resolved(ScheduleDefinition Definition, DateTimeOffset FirstUtc);

    /// <summary>Null when the spec cannot be placed in the future (a past date, an hour that is gone and has no next day).</summary>
    public static Resolved? Resolve(ScheduleSpec spec, DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime;
        switch (spec.Kind)
        {
            case ScheduleKind.Interval:
                var interval = new ScheduleDefinition(ScheduleKind.Interval, nowUtc + TimeSpan.FromMinutes(spec.IntervalMinutes), spec.IntervalMinutes);
                return new Resolved(interval, nowUtc + TimeSpan.FromMinutes(spec.IntervalMinutes));
            case ScheduleKind.Daily or ScheduleKind.Weekly:
                var days = spec.Kind == ScheduleKind.Daily ? WeekDays.None : spec.Days;
                var definition = new ScheduleDefinition(spec.Kind, null, 0, spec.Time ?? TimeSpan.Zero, days);
                return Recurrence.NextAfter(definition, zone, nowUtc) is { } first ? new Resolved(definition, first) : null;
        }

        if (spec.RelativeMinutes > 0)
        {
            var at = nowUtc + TimeSpan.FromMinutes(spec.RelativeMinutes);
            return new Resolved(new ScheduleDefinition(ScheduleKind.Once, at), at);
        }

        if (spec.Time is not { } time)
        {
            return null;
        }

        if (spec.Month is { } month && spec.Day is { } day)
        {
            var year = local.Year;
            DateTimeOffset? Place(int y) => day <= DateTime.DaysInMonth(y, month) ? Recurrence.ToUtc(new DateTime(y, month, day) + time, zone) : null;
            var candidate = Place(year);
            if (candidate is null || candidate <= nowUtc)
            {
                candidate = Place(year + 1);
            }

            return candidate is { } found ? new Resolved(new ScheduleDefinition(ScheduleKind.Once, found), found) : null;
        }

        if (spec.DayOffset is { } offset)
        {
            var at = Recurrence.ToUtc(local.Date.AddDays(offset) + time, zone);
            return at > nowUtc ? new Resolved(new ScheduleDefinition(ScheduleKind.Once, at), at) : null;
        }

        // Only a clock time: the next time the clock shows it (a bare 12-hour time means whichever of AM/PM comes first).
        var options = new List<TimeSpan> { time };
        if (spec.TimeIsBare && time.Hours is >= 1 and <= 12)
        {
            options = [time, time + TimeSpan.FromHours(12)];
        }

        DateTimeOffset? best = null;
        foreach (var option in options)
        {
            for (var dayStep = 0; dayStep <= 1; dayStep++)
            {
                var candidate = Recurrence.ToUtc(local.Date.AddDays(dayStep) + option, zone);
                if (candidate > nowUtc && (best is null || candidate < best))
                {
                    best = candidate;
                }
            }
        }

        return best is { } at2 ? new Resolved(new ScheduleDefinition(ScheduleKind.Once, at2), at2) : null;
    }

    private static readonly string[] ArabicDayNames = ["الأحد", "الاثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت"];

    /// <summary>"غدوة الساعة 9:00 صباحاً" / "every day at 8:00 PM": the local time with AM/PM always spelled out.</summary>
    public static string DescribeWhen(ScheduledTask task, TimeZoneInfo zone, DateTimeOffset nowUtc, bool arabic)
    {
        var def = task.Definition;
        string Clock(TimeSpan t)
        {
            var hour12 = t.Hours % 12 == 0 ? 12 : t.Hours % 12;
            var pm = t.Hours >= 12;
            return arabic
                ? $"{hour12}:{t.Minutes:00} {(pm ? "مساءً" : "صباحاً")}"
                : $"{hour12}:{t.Minutes:00} {(pm ? "PM" : "AM")}";
        }

        switch (def.Kind)
        {
            case ScheduleKind.Daily:
                return arabic ? $"كل يوم الساعة {Clock(def.TimeOfDay)}" : $"every day at {Clock(def.TimeOfDay)}";
            case ScheduleKind.Weekly:
                var names = Enum.GetValues<WeekDays>().Where(d => d != WeekDays.None && def.Days.HasFlag(d))
                    .Select(d => arabic ? ArabicDayNames[(int)Math.Log2((double)d)] : d.ToString()).ToList();
                return arabic
                    ? $"كل {string.Join(" و", names)} الساعة {Clock(def.TimeOfDay)}"
                    : $"every {string.Join(" and ", names)} at {Clock(def.TimeOfDay)}";
            case ScheduleKind.Interval:
                var minutes = def.IntervalMinutes;
                var every = minutes % 60 == 0 ? (arabic ? (minutes == 60 ? "كل ساعة" : minutes == 120 ? "كل ساعتين" : $"كل {minutes / 60} ساعات") : $"every {minutes / 60} hour(s)")
                    : arabic ? $"كل {minutes} دقيقة" : $"every {minutes} minutes";
                return every;
            default:
                var at = task.NextOccurrenceUtc ?? def.AtUtc ?? nowUtc;
                var localAt = TimeZoneInfo.ConvertTime(at, zone);
                var localNow = TimeZoneInfo.ConvertTime(nowUtc, zone);
                var dayDiff = (localAt.Date - localNow.Date).Days;
                var time = Clock(localAt.TimeOfDay);
                if (dayDiff == 0)
                {
                    return arabic ? $"اليوم الساعة {time}" : $"today at {time}";
                }

                if (dayDiff == 1)
                {
                    return arabic ? $"غدوة الساعة {time}" : $"tomorrow at {time}";
                }

                return arabic ? $"يوم {localAt:yyyy-MM-dd} الساعة {time}" : $"on {localAt:yyyy-MM-dd} at {time}";
        }
    }
}