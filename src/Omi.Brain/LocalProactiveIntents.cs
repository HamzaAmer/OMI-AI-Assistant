using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Omi.Scheduling;

namespace Omi.Brain;

/// <summary>
/// Deterministic local recognition of the owner's proactivity controls in Arabic, Libyan Arabic and English: the morning brief (on,
/// off, its time, show it now), the heads-up before appointments (on, off, how many minutes before) and the current settings. It runs
/// before scheduling, so "ذكرني قبل المواعيد بـ 30 دقيقة" is a setting, not a reminder. Only the general, plural forms count
/// ("before appointments", "قبل المواعيد"): "before my meeting" is about one appointment and stays a scheduling sentence.
/// </summary>
internal static class LocalProactiveIntents
{
    private const string BriefAr = @"(?:ال)?ملخص (?:ال)?(?:صباح|صبح|يومي)";
    private const string BriefEn = @"(?:the |my )?(?:morning|daily) brief(?:ing)?";
    private const string Appointments = @"(?:كل (?:ال)?موعد|(?:ال)?مواعيد(?:ي)?)";
    private const string AppointmentsEn = @"(?:(?:my |all |all my )?(?:appointments|meetings)|(?:each|every) (?:appointment|meeting))";
    private const string Minutes = @"(?:دقيقه|دقايق|دقائق|minutes?|mins?)";
    private const string HeadsUpAr = @"(?:ال)?(?:تنبيه|تنبيهات|تذكير) (?:اللي )?قبل " + Appointments;
    private const string HeadsUpEn = @"(?:the )?(?:heads[- ]?ups?|(?:reminders?|alerts?) before " + AppointmentsEn + ")";
    private const string On = @"(?:شغل|شغلي|فعل|رجع|ابدا)";
    private const string Off = @"(?:وقف|وقفلي|طفي|اطفي|الغ|الغي|بطل|عطل)";
    private const string Clock = @"(?<h>\d{1,2})(?:[:.](?<m>\d{2}))?(?: ?(?<ap>صباحا|الصبح|ص|مساء|م|am|pm))?";

    private static readonly (Regex Pattern, Func<Match, bool, LocalIntent?> Build)[] Rules = Build();

    private static (Regex, Func<Match, bool, LocalIntent?>)[] Build()
    {
        var rules = new List<(Regex, Func<Match, bool, LocalIntent?>)>();
        void Add(string pattern, Func<Match, bool, LocalIntent?> build) =>
            rules.Add((new Regex("^(?:" + pattern + ")$", RegexOptions.CultureInvariant | RegexOptions.Compiled), build));

        // ---- the morning brief
        Add($@"(?:(?:خلي|حط|اجعل|غير|بدل) (?:وقت )?)?{BriefAr} (?:(?:علي|ع|في|الي) )?(?:ال)?ساعه {Clock}|(?:set|move|change) {BriefEn} (?:time )?(?:to|at) {Clock}|{BriefEn} at {Clock}",
            (m, ar) => ClockMinute(m) is { } minute ? Do("brief_time", ar, minute) : null);
        Add($@"{On} {BriefAr}|(?:turn on|enable|start) {BriefEn}",
            (_, ar) => Do("brief_on", ar));
        Add($@"{Off} {BriefAr}|(?:turn off|disable|stop) {BriefEn}|(?:no|no more) {BriefEn}",
            (_, ar) => Do("brief_off", ar));
        Add($@"(?:(?:عطيني|هات|وريني|اعرض|شن|ايش) )?{BriefAr}|(?:give me |show me |show )?{BriefEn}",
            (_, ar) => Do("brief_now", ar, read: true));

        // ---- the heads-up before appointments
        Add($@"(?:نبهني|ذكرني|نبه(?:ني)? دايما) قبل {Appointments} (?:ب ?)?(?<n>\d{{1,3}}) {Minutes}|(?:نبهني|ذكرني) (?:ب ?)?(?<n2>\d{{1,3}}) {Minutes} قبل {Appointments}|(?:remind|warn|alert|notify) me (?<n3>\d{{1,3}}) {Minutes} before {AppointmentsEn}|(?:set )?{HeadsUpEn} (?:to )?(?<n4>\d{{1,3}}) {Minutes}(?: before(?: {AppointmentsEn})?)?",
            (m, ar) => Do("heads_up_minutes", ar, Number(m)));
        Add($@"{On} {HeadsUpAr}|(?:نبهني|ذكرني) قبل {Appointments}|(?:turn on|enable) {HeadsUpEn}|(?:remind|warn|alert|notify) me before {AppointmentsEn}",
            (_, ar) => Do("heads_up_on", ar));
        Add($@"{Off} {HeadsUpAr}|(?:لا تنبهني|ما تنبهنيش|متنبهنيش) قبل {Appointments}|(?:turn off|disable|stop) {HeadsUpEn}|(?:do not|dont|don t) (?:remind|warn|alert|notify) me before {AppointmentsEn}",
            (_, ar) => Do("heads_up_off", ar));

        // ---- the settings
        Add($@"(?:(?:شن|ايش|وش|شنو) (?:هي )?)?اعدادات (?:ال)?(?:مبادره|ملخص|تنبيهات)|(?:شن|ايش|وش|شنو) (?:وقت )?{BriefAr}|(?:show |what are )?(?:my )?(?:proactive|proactivity|brief|heads[- ]?up) settings|when is {BriefEn}",
            (_, ar) => Do("status", ar, read: true));
        return [.. rules];
    }

    public static LocalIntent? TryMatch(string utterance, bool arabic)
    {
        if (utterance.Length > 200 || !MayBeProactive(utterance))
        {
            return null;
        }

        // Diacritics and tatweel ("بـ 30") never change the meaning.
        var plain = new string([.. utterance.Where(c => !((int)c is >= 0x064B and <= 0x065F or 0x0640 or 0x0670))]);
        var folded = Regex.Replace(ScheduleParser.Fold(plain).Trim(), @"[؟?!.،,]+\s*$", string.Empty).Trim();
        folded = Regex.Replace(folded, @"\s+", " ");
        foreach (var (pattern, build) in Rules)
        {
            if (pattern.Match(folded) is { Success: true } match && build(match, arabic) is { } intent)
            {
                return intent;
            }
        }

        return null;
    }

    // Almost no command is about these settings: one cheap check keeps the instant path instant.
    private static bool MayBeProactive(string utterance)
    {
        var folded = ScheduleParser.Fold(utterance);
        return folded.Contains("ملخص", StringComparison.Ordinal) || folded.Contains("مواعيد", StringComparison.Ordinal)
            || folded.Contains("موعد", StringComparison.Ordinal) || folded.Contains("مبادره", StringComparison.Ordinal)
            || folded.Contains("brief", StringComparison.Ordinal) || folded.Contains("heads", StringComparison.Ordinal)
            || folded.Contains("appointment", StringComparison.Ordinal) || folded.Contains("meetings", StringComparison.Ordinal)
            || folded.Contains("meeting", StringComparison.Ordinal) || folded.Contains("proactiv", StringComparison.Ordinal);
    }

    private static LocalIntent Do(string action, bool arabic, int? minutes = null, bool read = false)
    {
        var args = new Dictionary<string, object> { ["action"] = action };
        if (minutes is { } m)
        {
            args["minutes"] = m;
        }

        // A change also remembers which language the owner used, so the notices speak it.
        if (!read)
        {
            args["lang"] = arabic ? "ar" : "en";
        }

        return new LocalIntent("proactive." + action, ProactiveTools.Settings, JsonSerializer.Serialize(args), r => Say(r, arabic));
    }

    private static int? Number(Match m) =>
        new[] { "n", "n2", "n3", "n4" }.Select(name => m.Groups[name]).FirstOrDefault(group => group.Success) is { } found
        && int.TryParse(found.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    // "7" is the morning (it is the morning brief); "7 pm", "7 مساء" and 24-hour times are read as written.
    private static int? ClockMinute(Match m)
    {
        var hour = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minute = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        var marker = m.Groups["ap"].Success ? m.Groups["ap"].Value : null;
        if (hour > 23 || minute > 59 || (marker is not null && hour is 0 or > 12))
        {
            return null;
        }

        if (marker is "مساء" or "م" or "pm" && hour < 12)
        {
            hour += 12;
        }
        else if (marker is "صباحا" or "الصبح" or "ص" or "am" && hour == 12)
        {
            hour = 0;
        }

        return hour * 60 + minute;
    }

    private static string Say(ToolResult result, bool arabic)
    {
        try
        {
            using var document = JsonDocument.Parse(result.Content);
            if (document.RootElement.TryGetProperty(arabic ? "ar" : "en", out var text) && text.GetString() is { Length: > 0 } sentence)
            {
                return sentence;
            }
        }
        catch (JsonException)
        {
            // Fall through.
        }

        return arabic ? "ما قدرتش أنفذ هذا الطلب." : "I couldn't do that.";
    }
}
