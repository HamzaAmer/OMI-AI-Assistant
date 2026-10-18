using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Intelligence;

namespace Jarvis.Brain;

/// <summary>
/// Deterministic recognition of the commands that start and steer agent tasks, in Arabic, Libyan Arabic and English: "work on this task:
/// ...", "what agent tasks are running", "what happened to the task", "pause / resume / cancel the task", "answer the task: ...". They
/// reach the hidden <c>agent_task</c> tool; no model is involved. The words "task" and "مهمة" already mean a scheduled task when a number
/// follows, so a numbered agent task is always spelled "agent task 3" / "مهمة الوكيل 3"; the bare words mean the agent task.
/// </summary>
internal static class LocalTaskIntents
{
    private const string Task = @"(?:ال)?(?:مهمه|task)";
    private const string AgentTask = @"(?:(?:ال)?مهمه (?:ال)?وكيل|(?:ال)?مهمه (?:ال)?ذكيه|agent task|ai task)";
    private const string Number = @"(?: (?:رقم |number |no |#)?(?<n>\d{1,6}))?";
    private const string Subject = "(?:" + AgentTask + Number + "|" + Task + ")";

    private static readonly (Regex Pattern, Func<Match, bool, LocalIntent?> Build)[] Rules = Build();

    [ThreadStatic]
    private static string? _display;

    private static (Regex, Func<Match, bool, LocalIntent?>)[] Build()
    {
        var rules = new List<(Regex, Func<Match, bool, LocalIntent?>)>();
        void Add(string pattern, Func<Match, bool, LocalIntent?> build) =>
            rules.Add((new Regex("^(?:" + pattern + ")$", RegexOptions.CultureInvariant | RegexOptions.Compiled), build));

        LocalIntent Act(string action, bool arabic, Match m, string? goal = null, string? text = null)
        {
            var args = new Dictionary<string, object> { ["action"] = action };
            if (goal is not null)
            {
                args["goal"] = goal.Length > 1000 ? goal[..1000] : goal;
            }

            if (text is not null)
            {
                args["text"] = text.Length > 300 ? text[..300] : text;
            }

            if (m.Groups["n"].Success && int.TryParse(m.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var reference))
            {
                args["ref"] = reference;
            }

            return new LocalIntent("task." + action, AgentTaskTools.Name, JsonSerializer.Serialize(args), r => Say(r, arabic));
        }

        // ---- start
        Add(@"اشتغل (?:علي|على) (?:(?:هالمهمه|هذه المهمه|هاذي المهمه|هذي المهمه|المهمه|مهمه):? ?)?(?<g>.{6,})", (m, ar) => Act("start", ar, m, goal: Pick(m.Groups["g"])));
        Add(@"(?:نفذ|ابدا|ابدا ب) (?:هالمهمه|هذه المهمه|هاذي المهمه|هذي المهمه|المهمه|مهمه):? ?(?<g>.{6,})", (m, ar) => Act("start", ar, m, goal: Pick(m.Groups["g"])));
        Add(@"(?:(?:start|begin|run) (?:an? |the |this )?(?:agent )?task:? ?(?<g>.{6,})|work on (?:this|the following)(?: task)?:? ?(?<g>.{6,})|(?:please )?work on:? (?<g>.{10,}))",
            (m, ar) => Act("start", ar, m, goal: Pick(m.Groups["g"])));

        // ---- steer
        Add(@"(?:(?:شن|ايش|وش|شنو) (?:ال)?مهام (?:اللي|الي) (?:شغاله|شغال|تشتغل|شغالين)|(?:شن|ايش|وش|شنو) (?:ال)?مهام (?:ال)?(?:شغاله|نشطه|جاريه)|(?:ال)?مهام (?:ال)?(?:شغاله|نشطه)|(?:what|which) (?:agent )?tasks are (?:running|active)|(?:list|show)(?: me)?(?: my)? (?:running |active )?agent tasks|agent tasks)",
            (m, ar) => Act("list", ar, m));
        Add(@"(?:(?:شن|ايش|وش|شنو) (?:صار|حصل|وضع|حاله) (?:في|ف|ب)? ?" + Subject + @"|وين وصلت " + Subject + @"|(?:what s|what is|whats) the status of (?:the )?" + Subject + @"|" + Subject + @" status|how is (?:the )?" + Subject + @" going|status of (?:the )?" + Subject + ")",
            (m, ar) => Act("status", ar, m));
        Add(@"(?:(?:وقف|وقفلي|اوقف|ايقاف) " + Subject + @"|pause (?:the )?" + Subject + ")", (m, ar) => Act("pause", ar, m));
        Add(@"(?:(?:كمل|كملي|استانف|رجع) " + Subject + @"|(?:resume|continue) (?:the )?" + Subject + ")", (m, ar) => Act("resume", ar, m));
        Add(@"(?:(?:الغي|الغ|الغيلي|الغا) " + Subject + @"|cancel (?:the )?" + Subject + ")", (m, ar) => Act("cancel", ar, m));
        Add(@"(?:(?:جاوب|رد علي|رد على) " + Subject + @":? ?(?<t>.{1,})|(?:answer|reply to) (?:the )?" + Subject + @":? ?(?<t>.{1,})|task answer:? ?(?<t>.{1,}))",
            (m, ar) => Act("answer", ar, m, text: Pick(m.Groups["t"])));
        return [.. rules];
    }

    private static string Pick(Group g) =>
        _display is { } d && g.Index + g.Length <= d.Length ? d.Substring(g.Index, g.Length).Trim() : g.Value.Trim();

    public static LocalIntent? TryMatch(string utterance, bool arabic)
    {
        if (utterance.Length > 1100)
        {
            return null;
        }

        // The same folding as the personal-agent rules: the folded text and the text as written have the same length.
        var display = new string([.. utterance.Where(c => !((int)c is >= 0x064B and <= 0x065F or 0x0640 or 0x0670))]);
        display = Regex.Replace(display.Trim(), @"[؟?!.،,]+\s*$", string.Empty).Trim();
        display = Regex.Replace(display, @"\s+", " ");
        var text = AgentText.Fold(display);
        if (text.Length != display.Length || !(text.Contains("مهم", StringComparison.Ordinal) || text.Contains("مهام", StringComparison.Ordinal) || text.Contains("task", StringComparison.Ordinal)
            || text.Contains("اشتغل", StringComparison.Ordinal) || text.Contains("work on", StringComparison.Ordinal)))
        {
            return null;
        }

        _display = display;
        try
        {
            foreach (var (pattern, build) in Rules)
            {
                if (pattern.Match(text) is { Success: true } match && build(match, arabic) is { } intent)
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
        }

        return result.Success ? (arabic ? "تمام." : "Done.") : (arabic ? "ما قدرت أنفذ الأمر." : "I couldn't do that.");
    }
}
