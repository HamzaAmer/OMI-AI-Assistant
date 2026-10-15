using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Scheduling;

namespace Jarvis.Brain;

/// <summary>
/// Deterministic local recognition of scheduling requests (create, list, pause, resume, cancel, run now, re-time, time zone) in
/// Arabic, Libyan Arabic and English. Anything ambiguous is asked about by the tool, never guessed.
/// </summary>
internal static class LocalScheduleIntents
{
    private const string Noun = @"(?:ال)?(?:تذكير(?:ه|ات)?|مهمه|مهام|موعد|مواعيد|مهامي|تذكيراتي|مواعيدي|reminders?|tasks?|schedules?)";
    private const string NumberPart = @"(?:(?:رقم|number|no|#)\s*)?(?<n>\d{1,5})";

    private static readonly Regex ListPattern = new(
        @"^(?:(?:شن|ايش|وش|شنو|وريني|اعرض|اعرضلي|show|list|what|whats|what are|display|tell me)\s+)*(?:(?:هي|هو|عندي|لدي|my|me|the|all|are)\s+)*" + Noun + @"(?:\s+(?:ال)?(?:جايه|القادمه|الجايه|upcoming|coming|next))?(?:\s+(?:ال)?(?:جايه|القادمه|الجايه|upcoming|coming|next))?$|^(?:شن|ايش|وش|شنو)\s+(?:عندي\s+)?(?:ال)?(?:مهام|مواعيد|تذكيرات)(?:\s+(?:ال)?(?:جايه|القادمه))?$|^upcoming\s+(?:tasks|reminders)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Cancel = Verb(@"الغي|الغيي|الغ|احذف|شيل|امسح|cancel|delete|remove");
    private static readonly Regex Pause = Verb(@"وقف|ايقاف|وقفلي|pause|stop|suspend");
    private static readonly Regex Resume = Verb(@"رجع|رجعلي|استانف|كمل|resume|restart|unpause");
    private static readonly Regex RunNow = new(@"^(?:شغل|نفذ|run|fire|trigger|send)\s+(?:ال)?(?:تذكير|مهمه|reminder|task)\s+" + NumberPart + @"\s+(?:الان|توا|now)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Edit = new(
        @"^(?:غير|عدل|بدل|change|reschedule|move|edit)\s+(?:(?:موعد|وقت|time of|the time of|the time)\s+)?(?:ال)?(?:تذكير|مهمه|reminder|task)\s+" + NumberPart + @"\s+(?:الي|ال|ل|to|for)\s+(?<when>.+)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ZoneRead = new(@"^(?:شن|ايش|وش|شنو|what)(?:\s+(?:هي|هو|is|my|the))*\s*(?:ال)?(?:منطقه زمنيه|منطقتي الزمنيه|timezone|time zone)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ZoneSet = new(@"^(?:غير|حدد|set|change)\s+(?:ال)?(?:منطقه زمنيه|منطقتي الزمنيه|timezone|time zone)\s+(?:الي|ال|to)\s+(?<z>[a-z][a-z0-9_/+\- ]{2,60})$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static Regex Verb(string verbs) => new(
        @"^(?:" + verbs + @")\s+(?:(?:(?:ال)?(?:تذكير|مهمه|موعد|reminder|task|schedule)\s+)(?:" + NumberPart + @"|(?<q>.{2,80}))|(?:(?:رقم|number|no|#)\s*)(?<n>\d{1,5}))$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static LocalIntent? TryMatch(string utterance, bool arabic)
    {
        // Almost every command is not a scheduling sentence: a cheap word check keeps the instant path instant.
        if (!MayBeScheduling(utterance))
        {
            return null;
        }

        var folded = Regex.Replace(ScheduleParser.Fold(utterance).Trim(), @"[؟?!.،,]+\s*$", string.Empty).Trim();
        folded = Regex.Replace(folded, @"\s+", " ");
        if (folded.Length == 0)
        {
            return null;
        }

        if (ZoneSet.Match(folded) is { Success: true } zoneSet)
        {
            // The id keeps the owner's spelling and case: it is looked up by the system, not folded.
            var original = Regex.Match(utterance, @"(?:الي|ال|to)\s+(?<z>[A-Za-z][A-Za-z0-9_/+\- ]{2,60})\s*[.؟?!]*$", RegexOptions.IgnoreCase);
            var zone = original.Success ? original.Groups["z"].Value.Trim() : zoneSet.Groups["z"].Value;
            return new LocalIntent("schedule.timezone.set", ScheduleTools.Timezone, JsonSerializer.Serialize(new { zone }), r => SayZone(r, arabic));
        }

        if (ZoneRead.IsMatch(folded))
        {
            return new LocalIntent("schedule.timezone", ScheduleTools.Timezone, "{}", r => SayZone(r, arabic));
        }

        if (ListPattern.IsMatch(folded))
        {
            return new LocalIntent("schedule.list", ScheduleTools.List, "{}", r => SayList(r, arabic));
        }

        if (RunNow.Match(folded) is { Success: true } run)
        {
            return Change("run_now", Number(run), null, null, arabic);
        }

        if (Edit.Match(folded) is { Success: true } edit)
        {
            return Change("edit", Number(edit), null, edit.Groups["when"].Value, arabic);
        }

        foreach (var (pattern, action) in new[] { (Cancel, "cancel"), (Pause, "pause"), (Resume, "resume") })
        {
            if (pattern.Match(folded) is { Success: true } m)
            {
                return Change(action, Number(m), m.Groups["q"].Success ? m.Groups["q"].Value.Trim() : null, null, arabic);
            }
        }

        // A schedule request: "remind me ...", "every day at ...", a command with a time. The tool parses it again with a live clock.
        return ScheduleParser.Parse(utterance) switch
        {
            ScheduleParse.None => null,
            _ => new LocalIntent("schedule.create", ScheduleTools.Create, JsonSerializer.Serialize(new { text = utterance.Length > 400 ? utterance[..400] : utterance }), r => SayCreate(r, arabic)),
        };
    }

    private static readonly HashSet<string> Markers = new(StringComparer.Ordinal)
    {
        "remind", "ping", "every", "daily", "after", "in", "at", "today", "tomorrow", "tonight", "pm", "am", "reminder", "reminders",
        "task", "tasks", "schedule", "schedules", "upcoming", "timezone", "zone", "cancel", "pause", "resume", "reschedule", "reminders",
        "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december",
    };

    private static readonly string[] ArabicStems =
    [
        "ذكر", "نبه", "تذكير", "مهام", "مهمه", "موعد", "مواعيد", "منطق", "بعد", "كل", "الساعه", "ساعه", "بكر", "غد", "اليوم", "الليل",
        "يوميا", "الغ", "وقف", "رجع", "شغل", "نفذ", "غير", "عدل", "بدل", "احذف", "امسح", "شيل", "ايقاف", "استانف",
    ];

    // Whole words only (English) or word starts (Arabic, which attaches prefixes), so "Calculator" never counts as "at".
    private static bool MayBeScheduling(string utterance)
    {
        var folded = ScheduleParser.Fold(utterance);
        foreach (var word in folded.Split([' ', '\t', ',', '،', '.', '؟', '?', '!', ':', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Markers.Contains(word))
            {
                return true;
            }

            foreach (var stem in ArabicStems)
            {
                if (word.StartsWith(stem, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            // "7pm", "9am", "10:30pm"
            if (word.Length > 2 && (word.EndsWith("pm", StringComparison.Ordinal) || word.EndsWith("am", StringComparison.Ordinal)) && char.IsDigit(word[0]))
            {
                return true;
            }
        }

        return false;
    }
    private static int? Number(Match match) =>
        match.Groups["n"].Success && int.TryParse(match.Groups["n"].Value, out var n) ? n : null;

    private static LocalIntent Change(string action, int? reference, string? query, string? text, bool arabic)
    {
        var args = new Dictionary<string, object> { ["action"] = action };
        if (reference is { } r)
        {
            args["ref"] = r;
        }

        if (query is not null)
        {
            args["query"] = query;
        }

        if (text is not null)
        {
            args["text"] = text;
        }

        return new LocalIntent("schedule." + action, ScheduleTools.Change, JsonSerializer.Serialize(args), result => SayChange(result, arabic));
    }

    // ------------------------------------------------------------------ owner-facing sentences

    private static JsonElement? Root(ToolResult result)
    {
        try
        {
            using var document = JsonDocument.Parse(result.Content);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static string Error(ToolResult result, bool ar)
    {
        var text = Root(result) is { } root && Str(root, "error") is { Length: > 0 } e ? e : null;
        return text ?? (ar ? "ما قدرتش أنفذ هذا الطلب." : "I couldn't do that.");
    }

    private static string SayCreate(ToolResult result, bool ar)
    {
        if (Root(result) is not { } root || !result.Success)
        {
            return Error(result, ar);
        }

        if (Str(root, "status") == "clarify")
        {
            return Str(root, ar ? "ar" : "en");
        }

        var task = root.GetProperty("task");
        var title = Str(task, "title");
        var when = Str(task, ar ? "whenAr" : "whenEn");
        if (Str(root, "project") is { Length: > 0 } project)
        {
            title += ar ? $" [مشروع {project}]" : $" [project {project}]";
        }

        var recurring = Str(task, "kind") != "once";
        var command = Str(task, "action") == "command";
        if (ar)
        {
            return command
                ? $"تمام. بنفذ «{title}» {when}. (رقم {task.GetProperty("ref").GetInt32()})"
                : recurring
                    ? $"تم. التذكير بيتكرر {when}: {title}. (رقم {task.GetProperty("ref").GetInt32()})"
                    : $"تمام. بنذكرك {when}: {title}. (رقم {task.GetProperty("ref").GetInt32()})";
        }

        return command
            ? $"Done. I will run \"{title}\" {when}. (#{task.GetProperty("ref").GetInt32()})"
            : recurring
                ? $"Done. I will remind you {when}: {title}. (#{task.GetProperty("ref").GetInt32()})"
                : $"Done. I will remind you {when}: {title}. (#{task.GetProperty("ref").GetInt32()})";
    }

    private static string SayList(ToolResult result, bool ar)
    {
        if (Root(result) is not { } root || !result.Success)
        {
            return Error(result, ar);
        }

        if (Str(root, "status") == "detail")
        {
            var task = root.GetProperty("task");
            var lines = new List<string> { $"#{task.GetProperty("ref").GetInt32()} {Str(task, "title")} — {Str(task, ar ? "whenAr" : "whenEn")} ({Str(task, "status")})" };
            foreach (var h in root.GetProperty("history").EnumerateArray())
            {
                lines.Add($"- {Str(h, "at")} {Str(h, "status")}{(h.TryGetProperty("late", out var l) && l.GetBoolean() ? (ar ? " (متأخر)" : " (late)") : string.Empty)}");
            }

            return string.Join("\n", lines);
        }

        var items = root.GetProperty("items").EnumerateArray().ToList();
        if (items.Count == 0)
        {
            return ar ? "ما عندك مهام ولا تذكيرات جاية." : "You have no upcoming reminders or tasks.";
        }

        var rows = items.Select(i => $"#{i.GetProperty("ref").GetInt32()} {Str(i, "title")} — {Str(i, ar ? "whenAr" : "whenEn")}{(Str(i, "status") == "paused" ? (ar ? " (موقوف)" : " (paused)") : string.Empty)}");
        return (ar ? $"عندك {items.Count}:\n" : $"You have {items.Count}:\n") + string.Join("\n", rows);
    }

    private static string SayChange(ToolResult result, bool ar)
    {
        if (Root(result) is not { } root || !result.Success)
        {
            return Error(result, ar);
        }

        var task = root.GetProperty("task");
        var n = task.GetProperty("ref").GetInt32();
        var title = Str(task, "title");
        return Str(root, "status") switch
        {
            "paused" => ar ? $"وقفت التذكير رقم {n}: {title}." : $"Paused #{n}: {title}.",
            "resumed" => ar ? $"رجعت التذكير رقم {n}: {title}. الجاي {Str(task, "whenAr")}." : $"Resumed #{n}: {title}. {Str(task, "whenEn")}.",
            "cancelled" => ar ? $"ألغيت التذكير رقم {n}: {title}." : $"Cancelled #{n}: {title}.",
            "deleted" => ar ? $"حذفت رقم {n} من السجل." : $"Deleted #{n} from the list.",
            "edited" => ar ? $"غيرت موعد رقم {n}: {Str(task, "whenAr")}." : $"Rescheduled #{n}: {Str(task, "whenEn")}.",
            "ran" => ar ? $"شغلت رقم {n} توا." : $"Ran #{n} now.",
            _ => ar ? "تم." : "Done.",
        };
    }

    private static string SayZone(ToolResult result, bool ar)
    {
        if (Root(result) is not { } root || !result.Success)
        {
            return Error(result, ar);
        }

        var zone = Str(root, "zone");
        return Str(root, "status") == "set"
            ? (ar ? $"تمام. المنطقة الزمنية للتذكيرات الآن: {zone}." : $"Done. Reminders now use the time zone {zone}.")
            : (ar ? $"المنطقة الزمنية للتذكيرات: {zone}." : $"Reminders use the time zone {zone}.");
    }
}