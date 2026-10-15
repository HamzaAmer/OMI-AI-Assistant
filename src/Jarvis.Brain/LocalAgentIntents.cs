using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Intelligence;

namespace Jarvis.Brain;

/// <summary>
/// Deterministic local recognition of personal-agent requests (focus, projects, goals, follow-ups, milestones, brief) in Arabic,
/// Libyan Arabic and English. Reads never reach the model. Every mutation is an explicit, clearly phrased command: nothing is
/// inferred from ordinary chat.
/// </summary>
internal static class LocalAgentIntents
{
    private static readonly string[] Stems =
    [
        "مشروع", "مشاريع", "هدف", "اهداف", "متابع", "تركيز", "نكمل", "نشتغل", "وضعي", "ملخص", "مرحل", "محلول", "روتين", "مفتوح", "اولوي",
        "project", "goal", "focus", "follow", "working", "pending", "next", "brief", "milestone", "routine", "resolved", "priority",
    ];

    private static readonly (Regex Pattern, Func<Match, string, bool, LocalIntent?> Build)[] Rules = Build();

    private static (Regex, Func<Match, string, bool, LocalIntent?>)[] Build()
    {
        var rules = new List<(Regex, Func<Match, string, bool, LocalIntent?>)>();
        void Add(string pattern, Func<Match, string, bool, LocalIntent?> build) =>
            rules.Add((new Regex("^(?:" + pattern + ")$", RegexOptions.CultureInvariant | RegexOptions.Compiled), build));

        LocalIntent Do(string action, string label, bool ar, string? name = null, string? text = null, int? reference = null, int? priority = null, string? date = null, string? project = null, int? other = null)
        {
            var args = new Dictionary<string, object> { ["action"] = action };
            if (name is not null) { args["name"] = Clip(name, 80); }
            if (text is not null) { args["text"] = Clip(text, 240); }
            if (reference is not null) { args["ref"] = reference.Value; }
            if (priority is not null) { args["priority"] = priority.Value; }
            if (date is not null) { args["date"] = date; }
            if (project is not null) { args["project"] = Clip(project, 80); }
            if (other is not null) { args["other"] = other.Value; }
            return new LocalIntent("agent." + label, AgentTools.Do, JsonSerializer.Serialize(args), r => Say(r, ar));
        }

        // ---- reads
        Add(@"(?:(?:شن|ايش|وش|شنو) (?:ال)?مشروع (?:اللي|الي|الحالي) (?:نشتغل|نخدم|اشتغل)\w*(?: عليه| فيه)?(?: توا)?|(?:شن|ايش|وش|شنو) (?:مركز|نشتغل|نخدم)\w*(?: عليه| فيه)?(?: توا)?|(?:شن|ايش) (?:ال)?(?:تركيز|مشروع) (?:ال)?حالي|what(?:s| is| am i| are we)? (?:i am |we are |i )?working on|what is my (?:current )?(?:focus|project)|current (?:project|focus))",
            (m, t, ar) => Do("focus", "focus", ar));
        Add(@"(?:(?:شن|ايش|وش|شنو) (?:ال)?مشاريع(?: عندي| متاعي)?|(?:وريني|اعرض|اعرضلي) (?:ال)?مشاريع(?: متاعي)?|(?:what|which) projects (?:do i have|are there)|(?:list|show)(?: me)?(?: my| all)? projects|my projects)",
            (m, t, ar) => Do("projects", "projects", ar));
        Add(@"(?:(?:شن|ايش) (?:ال)?(?:وضع|حاله) (?:مشروع )?(?<n>.+)|(?:وريني )?حاله (?:مشروع )?(?<n2>.+)|(?:show|what is)(?: the)? (?<n3>.+?) status|status of (?<n4>.+)|(?:show )?project (?<n5>.+) status)",
            (m, t, ar) => Do("project_status", "project_status", ar, name: First(m, "n", "n2", "n3", "n4", "n5")));
        Add(@"(?:(?:شن|ايش) (?:ال)?(?:مرحله|خطوه) (?:ال)?(?:جايه|الجايه|الجاي|التاليه|الجاية) (?:في|ف|ب) (?<n>.+)|what(?:s| is) next (?:for|in|on) (?<n2>.+)|next step (?:for|in) (?<n3>.+))",
            (m, t, ar) => Do("project_next", "project_next", ar, name: First(m, "n", "n2", "n3")));
        Add(@"(?:(?:شن|ايش) (?:نكمل|نكملو|نكمل فيه)(?: توا| الان)?|كمل من وين وقفنا|what(?:s| is)? next|what should (?:we|i) (?:do|continue)(?: next)?|where (?:did|were) we (?:stop|leave off)(?:ped)?|continue)",
            (m, t, ar) => Do("next", "next", ar));
        Add(@"(?:(?:عطيني|ورني|وريني|هات) (?:ال)?(?:وضعي|ملخص(?: سريع)?)|(?:شن|ايش) عندي (?:ال)?يوم|(?:شن|ايش) (?:ال)?(?:اشياء|حاجات|امور) (?:ال)?مهمه|brief me|give me a brief|what should i focus on|what(?:s| is) pending|my status)",
            (m, t, ar) => Do("brief", "brief", ar));
        Add(@"(?:(?:شن|ايش|وش|شنو) (?:ال)?اهدافي|(?:وريني|اعرض) (?:ال)?اهدافي|(?:what are |list |show )?my goals|list goals|show goals)",
            (m, t, ar) => Do("goals", "goals", ar));
        Add(@"(?:(?:شن|ايش|وش|شنو) (?:ال)?(?:حاجات|اشياء|مواضيع|متابعات) (?:ال)?(?:مفتوحه|معلقه)(?: عندي)?|(?:وريني|اعرض) (?:ال)?متابعات|(?:list |show )?(?:my )?(?:open )?(?:loops|follow[- ]?ups)|what(?:s| is) open)",
            (m, t, ar) => Do("loops", "loops", ar));
        Add(@"(?:(?:شن|ايش) (?:ال)?روتينات(?: متاعي| عندي)?|(?:list |show )?(?:my )?routines)",
            (m, t, ar) => Do("routines", "routines", ar));

        // ---- focus and projects
        Add(@"(?:(?:خلي|خلى|اجعل|حط|ثبت) (?<n>.+?) (?:هو )?(?:ال)?مشروع (?:ال)?(?:حالي|الحالي)|(?:غير|بدل) (?:ال)?تركيز(?: (?:ال)?حالي)? (?:الي|الى|ل) (?<n2>.+)|set (?<n3>.+?) as my (?:current )?(?:project|focus)|(?:switch|change) (?:my )?focus to (?<n4>.+)|focus on (?<n5>.+))",
            (m, t, ar) => Do("focus_set", "focus_set", ar, name: First(m, "n", "n2", "n3", "n4", "n5")));
        Add(@"(?:(?:امسح|الغي|الغ|شيل) (?:ال)?تركيز(?: (?:ال)?حالي)?|clear (?:my )?(?:current )?focus)",
            (m, t, ar) => Do("focus_clear", "focus_clear", ar));
        Add(@"(?:(?:ضيف|انشئ|سوي|اضف) مشروع:? (?<n>.+)|(?:create|add|new|start) (?:a )?project:? (?<n2>.+))",
            (m, t, ar) => Do("project_create", "project_create", ar, name: First(m, "n", "n2")));
        Add(@"(?:(?:وقف|ايقاف) مشروع (?<n>.+)|pause project (?<n2>.+))",
            (m, t, ar) => Do("project_pause", "project_pause", ar, name: First(m, "n", "n2")));
        Add(@"(?:(?:رجع|استانف) مشروع (?<n>.+)|resume project (?<n2>.+))",
            (m, t, ar) => Do("project_resume", "project_resume", ar, name: First(m, "n", "n2")));
        Add(@"(?:(?:خلص|كمل|سجل) مشروع (?<n>.+?)(?: (?:كمكتمل|مكتمل|مكتمله))?|mark project (?<n2>.+?) (?:as )?(?:done|complete|completed)|complete project (?<n3>.+))",
            (m, t, ar) => Do("project_complete", "project_complete", ar, name: First(m, "n", "n2", "n3")));
        Add(@"(?:(?:الخطوه|الخطوة) (?:ال)?(?:جايه|الجايه|الجاي|التاليه) (?:في|ف|ل) (?<n>.+?):? (?<t>.{3,})|set next step (?:for|of) (?<n2>.+?):? (?<t2>.{3,}))",
            (m, t, ar) => Do("project_next_action", "project_next_action", ar, name: First(m, "n", "n2"), text: First(m, "t", "t2")));

        // ---- goals
        Add(@"(?:(?:هدفي|ضيف هدف:?|اضف هدف:?|سجل هدف:?|add goal:?|new goal:?|my goal is|set a goal:?) ?(?<t>.+?)(?: (?:قبل|بحلول|by) (?<d>\d{4}-\d{2}-\d{2}))?)",
            (m, t, ar) => Do("goal_add", "goal_add", ar, text: Pick(m.Groups["t"]), date: m.Groups["d"].Success ? m.Groups["d"].Value : null));
        Add(@"(?:(?:خلص|كمل|انجز|complete|finish) (?:ال)?(?:هدف|goal) (?:رقم |number |#)?(?<n>\d+))",
            (m, t, ar) => Do("goal_complete", "goal_complete", ar, reference: Num(m)));
        Add(@"(?:(?:وقف|pause) (?:ال)?(?:هدف|goal) (?:رقم |number |#)?(?<n>\d+))",
            (m, t, ar) => Do("goal_pause", "goal_pause", ar, reference: Num(m)));
        Add(@"(?:(?:رجع|resume) (?:ال)?(?:هدف|goal) (?:رقم |number |#)?(?<n>\d+))",
            (m, t, ar) => Do("goal_resume", "goal_resume", ar, reference: Num(m)));
        Add(@"(?:(?:اولويه|priority of) (?:ال)?(?:هدف|goal) (?:رقم |number |#)?(?<n>\d+) (?:هي|to|is)? ?(?<p>[1-5]))",
            (m, t, ar) => Do("goal_priority", "goal_priority", ar, reference: Num(m), priority: int.Parse(m.Groups["p"].Value, CultureInfo.InvariantCulture)));
        Add(@"(?:(?:اربط|link) (?:ال)?(?:هدف|goal) (?:رقم |number |#)?(?<n>\d+) (?:ب|بمشروع|with|to) (?<p>.+))",
            (m, t, ar) => Do("goal_link", "goal_link", ar, reference: Num(m), name: Pick(m.Groups["p"])));

        // ---- follow-ups
        Add(@"(?:(?:خليها|خليه|خلي) متابعه:? ?(?<t>.+)|(?:ضيف |اضف |سجل )?متابعه:? (?<t2>.+)|(?:add )?follow[- ]?up:? (?<t3>.+)|follow up on (?<t4>.+))",
            (m, t, ar) => Do("loop_add", "loop_add", ar, text: First(m, "t", "t2", "t3", "t4")));
        Add(@"(?:(?:اعتبر|خلي|سجل) (?:ال)?(?:متابعه|موضوع) (?:رقم )?(?<n>\d+) (?:محلول|محلوله|مكتمل|خالص|resolved|done)|(?:resolve|close) (?:follow[- ]?up|loop) (?:#|number )?(?<n2>\d+)|(?:follow[- ]?up|loop) (?:#|number )?(?<n3>\d+) (?:is )?(?:resolved|done))",
            (m, t, ar) => Do("loop_resolve", "loop_resolve", ar, reference: Num(m)));
        Add(@"(?:(?:اعتبر|خلي|سجل) (?<q>.+?) (?:محلول|محلوله|خالص))",
            (m, t, ar) => Regex.IsMatch(m.Groups["q"].Value, @"^\d+$") ? null : Do("loop_resolve", "loop_resolve", ar, text: Pick(m.Groups["q"])));
        Add(@"(?:(?:خلي|حط) (?:ال)?متابعه (?:رقم )?(?<n>\d+) (?:معلقه|تنتظر|في الانتظار|waiting)|(?:follow[- ]?up|loop) (?:#|number )?(?<n2>\d+) (?:is )?waiting|waiting on (?:follow[- ]?up|loop) (?<n3>\d+))",
            (m, t, ar) => Do("loop_waiting", "loop_waiting", ar, reference: Num(m)));
        Add(@"(?:(?:خلي|حط) (?:ال)?متابعه (?:رقم )?(?<n>\d+) (?:عالقه|blocked)|(?:follow[- ]?up|loop) (?:#|number )?(?<n2>\d+) (?:is )?blocked)",
            (m, t, ar) => Do("loop_blocked", "loop_blocked", ar, reference: Num(m)));
        Add(@"(?:(?:اربط|link) (?:ال)?متابعه (?:رقم )?(?<n>\d+) (?:ب|ب?التذكير|with reminder|to reminder) ?(?:رقم )?(?<s>\d+)|link (?:follow[- ]?up|loop) (?<n2>\d+) to reminder (?<s2>\d+))",
            (m, t, ar) => Do("loop_link_schedule", "loop_link_schedule", ar, reference: Num(m), other: int.Parse(First(m, "s", "s2")!, CultureInfo.InvariantCulture)));

        // ---- milestones
        Add(@"(?:(?:ضيف|اضف) مرحله (?<t>.+?) (?:ل|الى|في|ف) (?<p>.+)|add milestone (?<t2>.+?) (?:to|for) (?<p2>.+))",
            (m, t, ar) => Do("milestone_add", "milestone_add", ar, name: First(m, "p", "p2"), text: First(m, "t", "t2")));
        Add(@"(?:سجل (?<t>.+?) (?:كمكتمله|مكتمله|كمكتمل|كمنجزه)(?: (?:في|ف) (?<p>.+))?|mark (?<t2>.+?) (?:as )?(?:done|complete|completed)(?: (?:in|for) (?<p2>.+))?)",
            (m, t, ar) => Regex.IsMatch(First(m, "t", "t2") ?? string.Empty, @"^(?:project|مشروع)\b") ? null
                : Do("milestone_done", "milestone_done", ar, text: First(m, "t", "t2"), name: First(m, "p", "p2")));

        // ---- routines
        Add(@"(?:(?:ضيف|سجل) روتين:? (?<t>.+?)(?: كل (?<d>\d+) (?:يوم|ايام))?|add routine:? (?<t2>.+?)(?: every (?<d2>\d+) days?)?)",
            (m, t, ar) => Do("routine_add", "routine_add", ar, text: First(m, "t", "t2"), other: int.TryParse(First(m, "d", "d2"), out var days) ? days : 1));
        Add(@"(?:(?:خلصت|سجل انجاز) (?:ال)?روتين (?:رقم )?(?<n>\d+)|routine (?:#|number )?(?<n2>\d+) done)",
            (m, t, ar) => Do("routine_done", "routine_done", ar, reference: Num(m)));
        return [.. rules];
    }

    // The folded text and the text the owner wrote have the same length, so a capture is read back in the owner's own spelling and case.
    [ThreadStatic]
    private static string? _display;

    private static string Pick(Group g) =>
        _display is { } d && g.Index + g.Length <= d.Length ? d.Substring(g.Index, g.Length) : g.Value;

    private static string? First(Match m, params string[] names) =>
        names.Select(n => m.Groups[n]).FirstOrDefault(g => g.Success && g.Value.Trim().Length > 0) is { } found ? Pick(found).Trim() : null;

    private static int? Num(Match m)
    {
        var group = m.Groups.Cast<Group>().Skip(1).FirstOrDefault(g => g.Success && g.Name.StartsWith('n') && int.TryParse(g.Value, NumberStyles.None, CultureInfo.InvariantCulture, out _));
        return group is null ? null : int.Parse(group.Value, CultureInfo.InvariantCulture);
    }

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..length];

    public static LocalIntent? TryMatch(string utterance, bool arabic)
    {
        if (utterance.Length > 260)
        {
            return null;
        }

        // Diacritics and tatweel are dropped first so the folded form and the display form stay the same length.
        var display = new string([.. utterance.Where(c => !((int)c is >= 0x064B and <= 0x065F or 0x0640 or 0x0670))]);
        display = Regex.Replace(display.Trim(), @"[؟?!.،,]+\s*$", string.Empty).Trim();
        display = Regex.Replace(display, @"\s+", " ");
        var text = AgentText.Fold(display);
        if (text.Length != display.Length || !MayBeAgent(text))
        {
            return null;
        }

        _display = display;
        try
        {
            foreach (var (pattern, build) in Rules)
            {
                if (pattern.Match(text) is { Success: true } match && build(match, text, arabic) is { } intent)
                {
                    return intent;
                }
            }
        }
        finally
        {
            _display = null;
        }

        return null;
    }

    private static bool MayBeAgent(string folded)
    {
        foreach (var word in folded.Split([' ', '\t', ',', '،', '.', '؟', '?', '!', ':', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var stem in Stems)
            {
                // Arabic words carry prefixes (ال، و، ب): a stem may sit inside. Latin stems must start the word.
                if (stem[0] > 0x7F ? word.Contains(stem, StringComparison.Ordinal) : word.StartsWith(stem, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string Say(ToolResult result, bool arabic)
    {
        try
        {
            using var document = JsonDocument.Parse(result.Content);
            var root = document.RootElement;
            if (root.TryGetProperty(arabic ? "ar" : "en", out var text) && text.GetString() is { Length: > 0 } sentence)
            {
                return sentence;
            }

            if (root.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } message)
            {
                return message;
            }
        }
        catch (JsonException)
        {
            // Fall through.
        }

        return arabic ? "ما قدرتش أنفذ هذا الطلب." : "I couldn't do that.";
    }
}