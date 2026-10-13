using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Memory;

namespace Jarvis.Brain;

/// <summary>
/// The deterministic memory commands of the instant path: exact, anchored phrasings of save / read / forget that need no model. They
/// only build calls to the typed memory tools (which apply <see cref="MemoryPolicy"/>); free-form or unclear requests are left to the
/// model, which can use the same tools. Values keep the owner's original spelling and case.
/// </summary>
internal static class LocalMemoryIntents
{
    public const int MaxUtteranceLength = 300;

    private const string What = "(?:شن|شنو|ايش|وش|ماذا|ما هي|ما هو|ما)";
    private const string Save = "(?:احفظ|احفظي|تذكر|تذكري|سجل|دون|خلي في بالك|خلي ببالك|remember|save|note|keep in mind)";
    private const string That = "(?: (?:ان|انو|انه|انها|that))?";
    private const string Forget = "(?:انس|انسي|forget)";
    private const string Erase = "(?:امسح|احذف|انس|انسي|forget|delete|clear|erase|remove)";
    private const string Style = "(?<style>مختصره|مختصر|قصيره|قصير|مفصله|مفصل|طويله|طويل|concise|short|brief|detailed|long|verbose)";
    private const string StyleWord = "(?:ال)?(?:مختصره|مختصر|قصيره|قصير|مفصله|مفصل|طويله|طويل|concise|short|brief|detailed|long|verbose)";
    private const string Lang = "(?<lang>العربيه|عربيه|عربي|الانجليزيه|انجليزيه|انجليزي|الانكليزيه|english|arabic)";
    private const string Replies = "(?:ال)?(?:ردود|اجابات|جوابات|replies|answers|responses)(?:ك|ي)?";
    private const string CategoryWord = "(?<c>تفضيلاتي|مشاريعي|مشروعي|اجهزتي|جهازي|اهدافي|هدفي|روتيني|علاقاتي|projects|devices|goals|routines|preferences)";

    private sealed record Rule(Regex Pattern, Func<Match, Spoken, bool, LocalIntent?> Build);

    private static readonly List<Rule> Primary = [];
    private static readonly List<Rule> Questions = [];

    static LocalMemoryIntents()
    {
        static Regex R(string pattern) => new("^(?:" + pattern + ")$", RegexOptions.CultureInvariant);

        // ---- credentials are refused deterministically, before anything else can read the line as a fact
        Primary.Add(new(R($"{Save}(?: .*)?"), (_, s, ar) =>
            MemoryPolicy.LooksSecret(s.Raw) ? SaveIntent("other", "note", Clip(s.Raw, 120), ar) : null));

        // ---- save: language and response style (known keys, deterministic)
        Primary.Add(new(R($"(?:{Save}{That} )?(?:(?:اني|انا|i) (?:نفضل|افضل|احب|prefer|like|love)|لغتي(?: المفضله)?(?: هي| هو)?|my (?:preferred |favorite |favourite )?language is|i prefer) {Lang}(?: (?:في|ف|مع|when|in|with|for) .+)?"),
            (m, s, ar) => SaveIntent("preferences", "preferred_language", s.Of(m, "lang"), ar)));
        Primary.Add(new(R($"(?:{Save}{That} )?(?:اني|انا|i) (?:نفضل|افضل|احب|prefer|like) {Replies} (?:ال)?{Style}(?: .*)?"),
            (m, s, ar) => StyleIntent(m, s, ar)));
        Primary.Add(new(R($"(?:{Save}{That} )?(?:i prefer|prefer) {Style} (?:replies|answers|responses)"), (m, s, ar) => StyleIntent(m, s, ar)));
        Primary.Add(new(R($"(?:(?:غيرها|غير تفضيلي|غير التفضيل|غير تفضيل|{Save}{That}) )?(?:و)?(?:خلي|خلى|اجعل|make|keep) (?:your )?{Replies} (?:ال)?{Style}(?: .*)?"),
            (m, s, ar) => StyleIntent(m, s, ar)));

        // ---- forget: language, response style, categories, information
        Primary.Add(new(R($"{Forget}(?: ان[يه]?)?(?: تفضيل(?:ي)?)? (?:ال)?(?:لغه|لغتي)(?: المفضله)?(?: .*)?|{Forget}(?: ان[يه]?)? (?:نفضل|افضل|احب) {Lang}(?: .*)?|forget (?:that i prefer |my (?:preferred )?)(?:language|arabic|english)(?: .*)?"),
            (_, _, ar) => ForgetIntent("{\"key\":\"preferred_language\"}", ar, fallback: false)));
        Primary.Add(new(R($"{Forget}(?: ان[يه]?)?(?: تفضيل(?:ي)?)?(?: نفضل| افضل| احب)? {Replies}(?: {StyleWord})?(?: .*)?|forget (?:that i prefer |my )?(?:response style|(?:concise|detailed|short|brief|long) (?:replies|answers|responses))"),
            (_, _, ar) => ForgetIntent("{\"key\":\"preferred_response_style\"}", ar, fallback: false)));
        Primary.Add(new(R($"{Erase}(?: كل)? (?:{CategoryWord}|my (?<c2>preferences|projects|devices|goals|routines))"),
            (m, _, ar) => ForgetIntent(JsonSerializer.Serialize(new { category = CategoryOf(m.Groups["c"].Success ? m.Groups["c"].Value : m.Groups["c2"].Value), all = "yes" }), ar, fallback: false)));
        Primary.Add(new(R($"{Erase} (?:ال)?(?:معلومه|معلومات)(?: عن| حول)? (?<q>.+)"),
            (m, s, ar) => ForgetIntent(JsonSerializer.Serialize(new { query = Clip(s.Of(m, "q"), 80), all = "yes" }), ar, fallback: false)));

        // ---- save: project, device, generic fact
        Primary.Add(new(R($"{Save}{That} (?:مشروع|project) (?<p>[^ ]+(?: [^ ]+)?) (?:وصل|وصلت|reached|is at|is in) (?:لمرحله|الي مرحله|مرحله|the|phase|stage)? ?(?<st>.+)"),
            (m, s, ar) => SaveIntent("projects", MemoryText.Slug(m.Groups["p"].Value) + "_status", s.Of(m, "st"), ar)));
        Primary.Add(new(R($"{Save}{That} (?:مشروعي(?: (?:الرئيسي|الحالي|الاساسي))?|مشروع (?:الرئيسي|الحالي|الاساسي)|my (?:main |current |primary )?project)(?: حاليا| now| currently)?(?: هو| هي| is)? (?<p>.+)"),
            (m, s, ar) => SaveIntent("projects", "main_project", s.Of(m, "p"), ar)));
        Primary.Add(new(R($"{Save}{That} (?:جهازي|my) (?:(?<role>الاساسي|الرئيسي|الاول|الثاني|main|primary|second) )?(?:جهاز |device |laptop |pc )?(?:اسمه|اسمها|هو|called|named|is) (?<n>.+)"),
            (m, s, ar) =>
            {
                var role = m.Groups["role"].Success ? m.Groups["role"].Value : "primary";
                var key = role is "الاساسي" or "الرئيسي" or "main" or "primary" ? "primary_device" : MemoryText.Slug(role) + "_device";
                return SaveIntent("devices", key, s.Of(m, "n"), ar);
            }));
        Primary.Add(new(R($"{Save}{That} (?<subj>.{{2,60}}?) (?:هو|هي|is|=) (?<val>.{{1,150}})"),
            (m, s, ar) => MemoryText.Slug(m.Groups["subj"].Value) is { Length: > 0 } slug ? SaveIntent("other", slug, s.Of(m, "val"), ar) : null));

        // ---- export
        Primary.Add(new(R("(?:صدر|اكتب|انسخ|export)(?: لي)?(?: ال)?(?: ذاكرتي| ذاكره| my memory| memory)(?: .*)?"),
            (_, _, ar) => new LocalIntent("memory.export", MemoryTools.Export, "{}", r => SayExport(r, ar))));

        // ---- read: everything, preferences, categories, one stored fact by name, about X
        Primary.Add(new(R(What + "(?: هو| هي)? (?:تعرف|تعرفه|تعرفين|عندك)(?: لي)? (?:علي|عني|عن نفسي)|" + What + " (?:المعلومات|الذاكره)(?: اللي)? (?:عندك|محفوظه)(?: عني| علي)?|what do you (?:know|remember) about me|show (?:me )?my (?:memory|profile)|what do you know"),
            (_, _, ar) => ListIntent(null, ar)));
        Primary.Add(new(R("(?:" + What + "(?: هي| هو)? )?(?:تفضيلاتي|تفضيلي)|(?:what are )?my preferences|what do i prefer"),
            (_, _, ar) => ListIntent("preferences", ar)));
        Primary.Add(new(R(What + " تعرف عن " + CategoryWord + "|what do you know about my " + CategoryWord),
            (m, _, ar) => ListIntent(CategoryOf(m.Groups["c"].Value), ar)));
        Primary.Add(new(R(What + "(?: هي| هو)? (?:ال)?لغه(?: اللي| التي)?(?: نفضلها| افضلها| المفضله)?(?: عندي| لدي)?|" + What + "(?: هي| هو)? لغتي(?: المفضله)?|(?:ال)?لغتي(?: المفضله)? " + What + "|(?:ال)?لغه المفضله " + What + "|what(?: s| is)? my (?:preferred |favorite |favourite )?language|what language do i prefer"),
            (_, _, ar) => KeyIntent("preferred_language", ar, ar ? "ما عنديش لغة مفضلة محفوظة ليك." : "I do not have a preferred language saved for you.")));
        Primary.Add(new(R(What + "(?: هو| هي)? (?:مشروعي(?: (?:الرئيسي|الحالي|الاساسي))?|(?:ال)?مشروع (?:ال)?(?:رئيسي|حالي|اساسي)(?: عندي| لدي)?)|what(?: s| is)? my (?:main |current |primary )?project"),
            (_, _, ar) => KeyIntent("main_project", ar, ar ? "ما عنديش مشروع رئيسي محفوظ ليك." : "I do not have a main project saved for you.")));
        Primary.Add(new(R(What + "(?: هو| هي)? (?:جهازي(?: (?:الاساسي|الرئيسي))?|(?:ال)?جهاز (?:ال)?(?:اساسي|رئيسي)(?: عندي| لدي)?)|what(?: s| is)? my (?:main |primary )?device"),
            (_, _, ar) => KeyIntent("primary_device", ar, ar ? "ما عنديش جهاز أساسي محفوظ ليك." : "I do not have a primary device saved for you.")));
        Primary.Add(new(R(What + " تعرف عن (?<q>.{2,60})|what do you know about (?<q2>.{2,60})"),
            (m, s, ar) => SearchIntent(Clip(s.Of(m, m.Groups["q"].Success ? "q" : "q2"), 80), ar, fallback: true)));

        // ---- free questions about a stored fact, and a generic forget (after the device rules)
        Questions.Add(new(R(What + "(?: هو| هي)? (?<q>.{3,60}?) (?:عندي|لدي|الخاص بي|الخاصه بي)|what(?: s| is) my (?<q2>.{3,50})"),
            (m, s, ar) => SearchIntent(Clip(s.Of(m, m.Groups["q"].Success ? "q" : "q2"), 80), ar, fallback: true)));
        Questions.Add(new(R($"{Forget}(?: ان[يه]?)? (?<q>.{{2,60}})"),
            (m, s, ar) => ForgetIntent(JsonSerializer.Serialize(new { query = Clip(s.Of(m, "q"), 80) }), ar, fallback: true)));
    }

    public static LocalIntent? TryMatch(string utterance, bool arabic, bool questions)
    {
        if (utterance.Length > MaxUtteranceLength)
        {
            return null;
        }

        var spoken = Spoken.From(utterance);
        if (spoken.Text.Length == 0)
        {
            return null;
        }

        foreach (var rule in questions ? Questions : Primary)
        {
            var match = rule.Pattern.Match(spoken.Text);
            if (match.Success && rule.Build(match, spoken, arabic) is { } intent)
            {
                return intent;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ the utterance, token-aligned so values keep their case

    private sealed class Spoken
    {
        private static readonly HashSet<string> Leading = new(StringComparer.Ordinal) { "jarvis", "جارفس", "يا", "please", "ممكن" };

        private readonly List<(string Original, int Start, int End)> _tokens = [];

        public string Text { get; private set; } = string.Empty;

        public string Raw { get; private set; } = string.Empty;

        public static Spoken From(string utterance)
        {
            var spoken = new Spoken { Raw = utterance };
            var builder = new System.Text.StringBuilder();
            var leading = true;
            foreach (var raw in utterance.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var original = LocalInputText.RemoveFormatting(raw).Trim('.', ',', '؟', '?', '!', '،', ';', '؛', ':', '"', '“', '”', '«', '»', '(', ')');
                var folded = LocalIntentRouter.Fold(original);
                if (folded.Length == 0)
                {
                    continue;
                }

                if (leading && Leading.Contains(folded))
                {
                    continue;
                }

                leading = false;
                if (builder.Length > 0)
                {
                    builder.Append(' ');
                }

                var start = builder.Length;
                builder.Append(folded);
                spoken._tokens.Add((original, start, builder.Length));
            }

            spoken.Text = builder.ToString();
            return spoken;
        }

        /// <summary>The owner's original words for a matched group.</summary>
        public string Of(Match match, string group)
        {
            var g = match.Groups[group];
            if (!g.Success)
            {
                return string.Empty;
            }

            var end = g.Index + g.Length;
            var words = _tokens.Where(t => t.End > g.Index && t.Start < end).Select(t => t.Original);
            return string.Join(' ', words).Trim();
        }
    }

    // ------------------------------------------------------------------ intents

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..length];

    private static string CategoryOf(string word) => word switch
    {
        "تفضيلاتي" or "preferences" => "preferences",
        "مشاريعي" or "مشروعي" or "projects" => "projects",
        "اجهزتي" or "جهازي" or "devices" => "devices",
        "اهدافي" or "هدفي" or "goals" => "goals",
        "روتيني" or "routines" => "routines",
        "علاقاتي" => "relationships",
        _ => "other",
    };

    private static LocalIntent SaveIntent(string category, string key, string value, bool ar) =>
        new("memory.save", MemoryTools.Save, JsonSerializer.Serialize(new { category, key, value }), r => SaySave(r, ar));

    private static LocalIntent? StyleIntent(Match m, Spoken s, bool ar)
    {
        var style = s.Of(m, "style");
        if (style.Length == 0)
        {
            style = m.Groups["style"].Value;
        }

        return style.Length == 0 ? null : SaveIntent("preferences", "preferred_response_style", style, ar);
    }

    private static LocalIntent ForgetIntent(string arguments, bool ar, bool fallback) =>
        new("memory.forget", MemoryTools.Forget, arguments, r => SayForget(r, ar), FallbackOnRefusal: fallback)
        {
            WhenModelUnavailable = () => ar ? "ما لقيتش معلومة مطابقة." : "I couldn't find a matching memory.",
        };

    private static LocalIntent ListIntent(string? category, bool ar) =>
        new("memory.list", MemoryTools.List, category is null ? "{}" : JsonSerializer.Serialize(new { category }), r => SayList(r, ar));

    private static LocalIntent KeyIntent(string key, bool ar, string missing) =>
        new("memory.read", MemoryTools.Search, JsonSerializer.Serialize(new { key }), r => SaySearch(r, ar, missing))
        {
            EmptyIsAnAnswer = true,
        };

    private static LocalIntent SearchIntent(string query, bool ar, bool fallback) =>
        new("memory.search", MemoryTools.Search, JsonSerializer.Serialize(new { query }), r => SaySearch(r, ar, null), FallbackOnRefusal: fallback)
        {
            WhenModelUnavailable = () => ar ? "ما عندي معلومة محفوظة عن هذا." : "I don't have anything saved about that.",
            EmptyIsAnAnswer = true,
        };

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

    private static string ErrorText(ToolResult result, bool ar)
    {
        var text = Root(result) is { } root && root.TryGetProperty("error", out var e) && e.GetString() is { Length: > 0 } t ? t : null;
        if (text is null)
        {
            return ar ? "ما قدرتش أنفذ هذا الطلب." : "I couldn't do that.";
        }

        if (text == MemoryTools.NoMatch)
        {
            return ar ? "ما لقيتش معلومة مطابقة." : "I couldn't find a matching memory.";
        }

        if (text.StartsWith(MemoryTools.AmbiguousPrefix, StringComparison.Ordinal))
        {
            var keys = text[MemoryTools.AmbiguousPrefix.Length..].Split(", ", StringSplitOptions.RemoveEmptyEntries);
            var labels = string.Join(ar ? "، " : ", ", keys.Select(k => MemoryWords.Label(k, ar)));
            return ar ? $"أكثر من معلومة تطابق: {labels}. أي واحدة تقصد؟" : $"Several memories match: {labels}. Which one do you mean?";
        }

        return text;
    }

    private static string SaySave(ToolResult result, bool ar)
    {
        if (!result.Success || Root(result) is not { } root)
        {
            return ErrorText(result, ar);
        }

        var status = root.GetProperty("status").GetString();
        var key = root.GetProperty("key").GetString() ?? string.Empty;
        var value = root.GetProperty("value").GetString() ?? string.Empty;
        var shown = MemoryWords.Value(key, value, ar);
        if (status == "unchanged")
        {
            return ar ? "هذه المعلومة محفوظة من قبل." : "Already saved.";
        }

        if (key == "preferred_language")
        {
            return ar ? $"حفظتها. بنستخدم {shown} كلغتك المفضلة." : $"Saved. I'll use {shown} as your preferred language.";
        }

        if (key == "preferred_response_style")
        {
            return ar ? $"حفظتها. بنخلي ردودي {shown}." : $"Saved. I'll keep my replies {shown}.";
        }

        var label = MemoryWords.Label(key, ar);
        return status == "updated"
            ? ar ? $"حدّثتها: {label} الآن {shown}." : $"Updated: {label} is now {shown}."
            : ar ? $"حفظتها: {label} — {shown}." : $"Saved: {label} — {shown}.";
    }

    private static string SayForget(ToolResult result, bool ar)
    {
        if (!result.Success || Root(result) is not { } root)
        {
            return ErrorText(result, ar);
        }

        var count = root.TryGetProperty("count", out var c) ? c.GetInt32() : 1;
        return count <= 1
            ? ar ? "تم نسيان المعلومة." : "Forgotten."
            : ar ? $"تم نسيان {count} معلومات." : $"Forgot {count} memories.";
    }

    private static IEnumerable<(MemoryCategory Category, string Key, string Value)> Items(JsonElement root)
    {
        if (!root.TryGetProperty("memories", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var item in list.EnumerateArray())
        {
            var category = Enum.TryParse<MemoryCategory>(item.GetProperty("category").GetString(), true, out var parsed) ? parsed : MemoryCategory.Other;
            yield return (category, item.GetProperty("key").GetString() ?? string.Empty, item.GetProperty("value").GetString() ?? string.Empty);
        }
    }

    private static string SayList(ToolResult result, bool ar)
    {
        if (!result.Success || Root(result) is not { } root)
        {
            return ErrorText(result, ar);
        }

        var items = Items(root).OrderBy(i => i.Category).ThenBy(i => i.Key, StringComparer.Ordinal).ToList();
        if (items.Count == 0)
        {
            return ar ? "ما عندي شي محفوظ عنك لحد الآن." : "I don't have anything saved about you yet.";
        }

        var lines = new List<string> { ar ? "هذا اللي أعرفه عنك:" : "Here is what I know about you:" };
        foreach (var group in items.GroupBy(i => i.Category))
        {
            lines.Add(MemoryWords.Category(group.Key, ar) + ":");
            lines.AddRange(group.Select(i => $"- {MemoryWords.Label(i.Key, ar)}: {MemoryWords.Value(i.Key, i.Value, ar)}"));
        }

        return string.Join("\n", lines);
    }

    private static string SaySearch(ToolResult result, bool ar, string? missing)
    {
        if (!result.Success && Root(result) is { } failed && failed.TryGetProperty("error", out var error) && error.GetString() == MemoryTools.NoMatch)
        {
            return missing ?? (ar ? "ما عندي معلومة محفوظة عن هذا." : "I don't have anything saved about that.");
        }

        if (!result.Success || Root(result) is not { } root)
        {
            return ErrorText(result, ar);
        }

        var items = Items(root).ToList();
        if (items.Count == 0)
        {
            return ar ? "ما عندي معلومة محفوظة عن هذا." : "I don't have anything saved about that.";
        }

        if (items.Count == 1)
        {
            var (_, key, value) = items[0];
            var shown = MemoryWords.Value(key, value, ar);
            return key switch
            {
                "preferred_language" => ar ? $"لغتك المفضلة هي {shown}." : $"Your preferred language is {shown}.",
                "preferred_response_style" => ar ? $"تفضّل ردودًا {shown}." : $"You prefer {shown} replies.",
                "main_project" => ar ? $"مشروعك الرئيسي هو {shown}." : $"Your main project is {shown}.",
                "primary_device" => ar ? $"جهازك الأساسي هو {shown}." : $"Your primary device is {shown}.",
                "preferred_name" => ar ? $"اسمك المفضل هو {shown}." : $"Your preferred name is {shown}.",
                _ => $"{MemoryWords.Label(key, ar)}: {shown}",
            };
        }

        return string.Join("\n", items.Select(i => $"- {MemoryWords.Label(i.Key, ar)}: {MemoryWords.Value(i.Key, i.Value, ar)}"));
    }

    private static string SayExport(ToolResult result, bool ar)
    {
        if (!result.Success || Root(result) is not { } root)
        {
            return ErrorText(result, ar);
        }

        var file = root.GetProperty("file").GetString();
        return ar ? $"صدّرت ذاكرتك إلى الملف {file} في مجلد بيانات JARVIS." : $"Exported your memory to {file} in the JARVIS data folder.";
    }
}
