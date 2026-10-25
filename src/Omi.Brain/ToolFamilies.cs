using System.Text;
using System.Text.Json;

namespace Omi.Brain;

/// <summary>
/// One stable group of model-visible tools. Membership is an explicit list of tool names (a tool belongs to exactly one family), so a
/// new tool that nobody classified is found by the catalog check instead of silently never being offered.
/// </summary>
public sealed record ToolFamily(string Id, string Description, string[] Tools, string[] Cues)
{
    public bool Owns(string toolName) => Tools.Contains(toolName, StringComparer.Ordinal);
}

/// <summary>What the model is offered for one request, and why.</summary>
public enum ToolPlan
{
    /// <summary>No tools: general knowledge or chat.</summary>
    None,

    /// <summary>The families' tools, within the schema budget.</summary>
    Selected,

    /// <summary>The request asks for an action but no tools could be chosen safely: nothing is sent and the owner is asked to rephrase.</summary>
    Unplanned,
}

/// <summary>
/// Bounded tool selection. The tool schemas are most of a model request, so a request is never sent the whole registry: a plain
/// knowledge question carries none, a request that names a family of work carries only that family's tools (at most
/// <see cref="MaxFamilies"/>, within <see cref="SchemaBudgetCharacters"/> as a hard limit), and a request that is unclear is classified
/// by a tiny Stage-1 model call that sees family ids and one-line descriptions only, never schemas. Cue matching is by whole
/// normalized words and explicit word combinations, never by substring, so an Arabic comparative such as "أكبر" (largest) can never
/// be read as the verb "كبّر" (maximize).
/// </summary>
public static class ToolFamilies
{
    public const int MaxFamilies = 3;

    /// <summary>
    /// The most schema text one request may carry (about 3k tokens). Derived from the smallest free tier in the chain: Groq's free plan
    /// allows 8k tokens a minute, and the system prompt, the question, memory and history share that budget with the schemas.
    /// No family and no combination of families may exceed it.
    /// </summary>
    public const int SchemaBudgetCharacters = 12_000;

    // Cue syntax (words are normalized like the request): "word" is one whole word; "a+b" needs both; "a|b" is either; "a b" is two
    // adjacent words; a leading "=" means the word must be written exactly (no definite article "ال" accepted).
    public static readonly IReadOnlyList<ToolFamily> All =
    [
        new("files", "list, search, read, create, copy, move, rename, delete and archive files and folders; disk space; recycle bin",
            [
                "fs_list", "fs_info", "fs_search", "fs_read_text", "fs_create_folder", "fs_write_text", "fs_copy", "fs_move", "fs_rename", "fs_delete", "fs_open",
                "archive_list", "archive_create", "archive_extract", "recycle_bin", "recycle_restore", "recycle_empty", "storage_report", "file_operations", "list_fixed_drives",
            ],
            [
                "ملف", "ملفات", "مجلد", "مجلدات", "فولدر", "قرص", "اقراص", "مساحة", "تخزين", "سلة المحذوفات", "سلة المهملات", "تنزيلات", "downloads",
                "=احذف", "=امسح", "=انسخ", "=انقل", "ضغط+ملف|ملفات|مجلد", "zip", "unzip", "archive",
                "file", "files", "folder", "folders", "directory", "free space", "disk space", "storage space", "drive space", "disk usage", "c drive", "d drive", "recycle", "download", "desktop", "documents", "delete", "copy", "move", "rename",
            ]),
        new("applications", "find, open, close and force-close programs, and install or update software",
            [
                "find_applications", "list_installed_applications", "is_application_running", "open_application", "close_application", "terminate_process",
                "list_open_applications", "software_search", "software_list", "software_info", "software_change",
            ],
            [
                "=افتح", "=افتحلي", "=شغل", "=شغلي", "=سكر", "=سكرلي", "=اقفل", "=اغلق", "تطبيق", "تطبيقات", "برنامج", "برامج", "شغال", "مفتوح", "مفتوحة",
                "=ثبت", "تثبيت", "winget",
                "open", "launch", "close", "app", "apps", "application", "applications", "program", "programs", "install", "uninstall", "upgrade", "software", "kill",
            ]),
        new("windows_ui", "windows (focus, minimize, maximize) and the controls inside an application window",
            [
                "list_application_windows", "get_active_window", "get_window_info", "focus_window", "minimize_window", "maximize_window", "restore_window",
                "inspect_window_ui", "find_ui_element", "invoke_ui_element", "set_ui_text", "scroll_ui", "set_ui_range", "input_fallback",
            ],
            [
                "نافذة", "نوافذ", "=كبر", "=صغر", "=رجع", "=اضغط", "زر", "حقل", "خانة", "=اكتب+حقل|خانة|مربع|field|box", "=انزل+فوق|تحت|الصفحة|الاسفل|لتحت", "=طلع+فوق|تحت|الصفحة|الاعلى|لفوق",
                "window", "windows", "click", "scroll", "minimize", "maximize", "minimise", "maximise", "restore+window|windows", "button", "textbox", "type+field|box|text",
            ]),
        new("pc_controls", "volume, brightness, Wi-Fi/Bluetooth, clipboard, notifications, screenshots, media, audio and display settings, sleep/lock/shutdown/restart",
            [
                "get_system_controls", "get_clipboard_text", "set_clipboard_text", "clear_clipboard", "set_volume", "set_brightness", "set_radio", "show_notification",
                "power_action", "take_screenshot", "send_file", "media_status", "media_control", "audio_devices", "audio_device", "display_status", "display_change",
            ],
            [
                "صوت", "سطوع", "ضوء الشاشة", "ضي الشاشة", "واي فاي", "wifi", "بلوتوث", "حافظة", "اشعار", "اشعارات",
                "اطفاء", "ريستارت", "لقطة شاشة", "صورة الشاشة", "سكرين شوت", "موسيقى", "اغنية", "سماعة", "سماعات", "ميكروفون", "دقة الشاشة", "شاشتين",
                "volume", "mute", "brightness", "bluetooth", "clipboard", "notification", "notifications", "shutdown", "restart", "sleep", "hibernate", "lock+pc|computer|screen|laptop",
                "screenshot", "music", "song", "pause", "speaker", "speakers", "microphone", "headphones", "resolution", "monitor", "monitors",
            ]),
        new("system_status", "battery, CPU and memory use, running processes, system and network status",
            ["get_system_status", "list_processes", "is_process_running", "top_processes", "network_status", "network_test", "network_reconnect"],
            [
                "بطارية", "جهازي", "حالة+الجهاز|النظام", "استخدام+المعالج|معالج|رام|ذاكرة", "عمليات", "انترنت", "شبكة", "ping", "dns",
                "battery", "uptime", "processes", "internet", "network", "cpu+usage|load", "ram+usage", "memory+usage", "system+status", "pc+status",
            ]),
        new("browser", "the OMI browser: open sites, read and search pages, click and fill, tabs, downloads",
            ["browser_tabs", "browser_page", "browser_do", "downloads_status", "download_manage"],
            [
                "متصفح", "موقع", "مواقع", "صفحة", "صفحات", "رابط", "روابط", "تبويب", "تبويبات", "دور+صفحة|الصفحة|الموقع|المتصفح", "تحميل", "تنزيل",
                "browser", "website", "websites", "webpage", "url", "link", "links", "navigate", "tab", "tabs", "browse", "find+page", "site",
            ]),
        new("memory", "save, search and forget what the owner asked OMI to remember",
            ["memory_save", "memory_forget", "memory_search", "memory_list", "memory_export"],
            ["=تذكر", "=انسى", "ذاكرتي", "ماذا+تعرف|تتذكر", "remember", "forget+about|that", "what+you+remember|know+about+me"]),
        new("calendar", "the owner's Google Calendar: list events of a day, add an event",
            ["calendar_events", "calendar_add_event"],
            [
                "تقويم", "تقويمي", "كالندر", "كاليندر", "اجتماع", "اجتماعات", "جدولي", "موعد+جوجل|التقويم|تقويمي",
                "calendar", "agenda", "meeting", "meetings", "event", "events", "google+calendar",
            ]),
        new("email", "the owner's Gmail: search and read emails, send an email or a reply",
            ["gmail_search", "gmail_read", "gmail_send"],
            [
                "ايميل", "ايميلات", "ايميلي", "بريد", "بريدي", "جيميل", "وارد", "inbox",
                "email", "emails", "mail", "mails", "gmail", "unread", "reply+email|mail",
            ]),
        new("web", "live information from the internet: weather and forecast, currency, crypto and gold prices, news headlines, web search",
            ["weather", "market_price", "news_headlines", "web_search"],
            [
                "طقس", "الجو", "درجة الحرارة", "حرارة", "مطر", "امطار", "سعر الصرف", "دولار", "دينار", "يورو", "بيتكوين", "بتكوين", "ذهب", "عملة", "عملات", "اخبار", "خبر", "عناوين",
                "ابحث+نت|انترنت|ويب|جوجل|قوقل", "دور+نت|انترنت|ويب|جوجل|قوقل",
                "weather", "forecast", "temperature", "rain", "exchange rate", "dollar", "euro", "bitcoin", "btc", "crypto", "gold", "news", "headlines",
                "search+web|internet|online|google", "look up", "google",
            ]),
    ];

    private static readonly string[] Explanatory =
    [
        "اشرح", "شرح", "ما هو", "ما هي", "ماهو", "ماهي", "ما معنى", "ماذا يعني", "كيف يعمل", "كيف تعمل", "ما الفرق", "الفرق بين", "وضح", "عرف لي",
        "explain", "what is", "what are", "difference between", "how does", "how do", "define", "meaning of",
    ];

    // Words that tie a question to this computer or to the moment: an explanatory question with none of them (and no family cue) is general knowledge.
    private static readonly string[] Personal =
    [
        "جهازي", "حاسوبي", "كمبيوتري", "لابتوبي", "عندي", "عندك", "الان", "حاليا", "my", "mine", "now", "currently", "this+pc|computer|laptop",
    ];

    // Imperative or request verbs. Used only to decide what to do when tools cannot be chosen: an action request must not be answered in words.
    private static readonly string[] ActionVerbs =
    [
        "افتح", "افتحلي", "شغل", "شغلي", "سكر", "سكرلي", "اقفل", "اغلق", "احذف", "امسح", "انسخ", "انقل", "غير", "بدل", "ارفع", "خفض", "نقص", "زيد", "قلل", "اطفي", "ارسل",
        "ثبت", "حمل", "نزل", "اعمل", "سوي", "خلي", "اضغط", "اكتب", "ابحث", "دور", "جيب", "هات", "اعرض", "اظهر", "ورني", "وريني", "روح", "ذكرني", "احفظ",
        "open", "close", "delete", "remove", "copy", "move", "rename", "send", "install", "uninstall", "set", "turn", "change", "create", "make", "run", "start", "stop",
        "kill", "download", "save", "write", "click", "find", "show", "list", "search", "play", "pause", "mute", "navigate", "browse", "remind",
    ];

    private static readonly Dictionary<string, Cue[]> Compiled = All.ToDictionary(f => f.Id, f => f.Cues.Select(Cue.Parse).ToArray(), StringComparer.Ordinal);
    private static readonly Cue[] ExplanatoryCues = [.. Explanatory.Select(Cue.Parse)];
    private static readonly Cue[] PersonalCues = [.. Personal.Select(Cue.Parse)];
    private static readonly Cue[] ActionCues = [.. ActionVerbs.Select(w => Cue.Parse("=" + w))];

    /// <summary>True when the request is plainly general knowledge: explanatory phrasing and nothing about this computer, an action or a family of work.</summary>
    public static bool IsKnowledgeOnly(string? request)
    {
        if (string.IsNullOrWhiteSpace(request))
        {
            return false;
        }

        var words = Words.Of(request);
        return ExplanatoryCues.Any(c => c.Matches(words)) && !PersonalCues.Any(c => c.Matches(words)) && !ActionCues.Any(c => c.Matches(words))
            && !All.Any(f => Compiled[f.Id].Any(c => c.Matches(words)));
    }

    /// <summary>True when the request asks OMI to do something (as opposed to explain or chat).</summary>
    public static bool IsActionRequest(string? request)
    {
        if (string.IsNullOrWhiteSpace(request))
        {
            return false;
        }

        var words = Words.Of(request);
        return ActionCues.Any(c => c.Matches(words)) || All.Any(f => Compiled[f.Id].Any(c => c.Matches(words)));
    }

    /// <summary>The families the request names, most cues first, at most <see cref="MaxFamilies"/>. Empty when it names none.</summary>
    public static IReadOnlyList<ToolFamily> Classify(string? request)
    {
        if (string.IsNullOrWhiteSpace(request))
        {
            return [];
        }

        var words = Words.Of(request);
        return [.. All
            .Select((family, order) => (family, order, hits: Compiled[family.Id].Count(c => c.Matches(words))))
            .Where(x => x.hits > 0)
            .OrderByDescending(x => x.hits).ThenBy(x => x.order)
            .Take(MaxFamilies)
            .Select(x => x.family)];
    }

    /// <summary>True when a whole registry is within the schema budget, so sending it whole is itself bounded (only a small embedded registry; the real one never is).</summary>
    public static bool FitsBudget(IReadOnlyList<LlmToolDefinition> registry) => SchemaCharacters(registry) <= SchemaBudgetCharacters;

    public static int SchemaCharacters(IEnumerable<LlmToolDefinition> tools) => tools.Sum(t => t.Name.Length + t.Description.Length + t.ParametersSchemaJson.Length);

    /// <summary>The approximate schema size of a family in the given registry (characters of name, description and schema).</summary>
    public static int Cost(IReadOnlyList<LlmToolDefinition> registry, ToolFamily family) => SchemaCharacters(registry.Where(t => family.Owns(t.Name)));

    /// <summary>
    /// The tools for the chosen families, in order, within the hard schema budget: a family that would overflow it (alone or together
    /// with those already chosen) is left out, whether or not it is the first. Possibly empty, never over budget, never the whole registry.
    /// </summary>
    public static IReadOnlyList<LlmToolDefinition> ToolsFor(IReadOnlyList<LlmToolDefinition> registry, IEnumerable<ToolFamily> families)
    {
        var used = 0;
        var chosen = new List<ToolFamily>();
        foreach (var family in families)
        {
            var cost = Cost(registry, family);
            if (used + cost > SchemaBudgetCharacters)
            {
                continue;
            }

            chosen.Add(family);
            used += cost;
        }

        return [.. registry.Where(t => chosen.Any(f => f.Owns(t.Name)))];
    }

    /// <summary>The Stage-1 prompt: ids and one-line descriptions only, so it stays tiny and can never leak a schema.</summary>
    public static string SelectorPrompt() =>
        "Decide which tool families the owner's request needs. Reply with JSON only, no other text: " +
        "{\"needs_tools\": true|false, \"families\": [ids]}. Use at most 2 ids, only from this list; use needs_tools=false and an empty list " +
        "for chat and general knowledge.\n" + string.Join("\n", All.Select(f => $"- {f.Id}: {f.Description}"));

    /// <summary>
    /// Validates the Stage-1 answer. Unknown ids are dropped, duplicates removed, the count capped. Null for anything that is not the
    /// expected object, so a malformed answer selects nothing instead of guessing.
    /// </summary>
    public static IReadOnlyList<ToolFamily>? ParseSelection(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return null;
        }

        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(answer[start..(end + 1)]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("needs_tools", out var needs) || needs.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            if (needs.ValueKind == JsonValueKind.False)
            {
                return [];
            }

            if (!root.TryGetProperty("families", out var ids) || ids.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var chosen = new List<ToolFamily>();
            foreach (var id in ids.EnumerateArray())
            {
                if (id.ValueKind == JsonValueKind.String && All.FirstOrDefault(f => f.Id == id.GetString()) is { } family && !chosen.Contains(family))
                {
                    chosen.Add(family);
                }
            }

            return [.. chosen.Take(MaxFamilies)];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- matching ----

    /// <summary>The words of a request, normalized: lower case, no diacritics or tatweel, one form of alef, ya and ta marbuta, and each word also without a leading "ال".</summary>
    private sealed class Words
    {
        public required IReadOnlyList<string> Ordered { get; init; }

        public required HashSet<string> Plain { get; init; }

        public required HashSet<string> WithoutArticle { get; init; }

        public static Words Of(string text)
        {
            var ordered = Tokenize(text);
            return new Words
            {
                Ordered = ordered,
                Plain = [.. ordered],
                WithoutArticle = [.. ordered.Select(StripArticle)],
            };
        }
    }

    private static string StripArticle(string word) => word.Length > 4 && word.StartsWith("ال", StringComparison.Ordinal) ? word[2..] : word;

    internal static IReadOnlyList<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var raw in text.ToLowerInvariant())
        {
            var ch = raw switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ى' => 'ي',
                'ة' => 'ه',
                _ => raw,
            };
            if (ch is >= 'ً' and <= 'ٟ' or 'ٰ' or 'ـ')
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    // One cue: all of its parts must match (AND); a part is one of several alternatives (OR); an alternative is a whole word or adjacent words.
    private sealed class Cue
    {
        private readonly (string[] Words, bool Exact)[][] _parts;

        private Cue((string[] Words, bool Exact)[][] parts) => _parts = parts;

        public static Cue Parse(string text) => new([.. text.Split('+').Select(part => part.Split('|').Select(alternative =>
        {
            var exact = alternative.StartsWith('=');
            var words = Tokenize(exact ? alternative[1..] : alternative);
            return (Words: words.ToArray(), Exact: exact);
        }).Where(a => a.Words.Length > 0).ToArray())]);

        public bool Matches(Words request) => _parts.Length > 0 && _parts.All(part => part.Any(a => MatchesAlternative(a.Words, a.Exact, request)));

        private static bool MatchesAlternative(string[] words, bool exact, Words request)
        {
            if (words.Length == 1)
            {
                return request.Plain.Contains(words[0]) || !exact && request.WithoutArticle.Contains(words[0]);
            }

            var haystack = request.Ordered;
            for (var i = 0; i + words.Length <= haystack.Count; i++)
            {
                var all = true;
                for (var j = 0; j < words.Length && all; j++)
                {
                    all = haystack[i + j] == words[j] || !exact && StripArticle(haystack[i + j]) == words[j];
                }

                if (all)
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>One family in a runtime tool catalog, measured (counts only, never the schemas).</summary>
public sealed record ToolFamilyReport(string FamilyId, int ToolCount, int SchemaCharacters, int ApproxSchemaTokens, bool FitsBudget);

/// <summary>
/// A provider-neutral picture of the model-visible tools after the runtime was composed: the real members of every family, their
/// schema cost, and any tool that no family (or more than one) claims. Built from the live registry, so it is never a second registry.
/// </summary>
public sealed record ToolCatalogSnapshot(IReadOnlyList<ToolFamilyReport> Families, IReadOnlyList<string> Orphans, IReadOnlyList<string> Duplicates, int TotalTools, int TotalSchemaCharacters)
{
    public static ToolCatalogSnapshot Create(IReadOnlyList<LlmToolDefinition> tools)
    {
        var reports = ToolFamilies.All
            .Select(f =>
            {
                var members = tools.Where(t => f.Owns(t.Name)).ToList();
                var chars = ToolFamilies.SchemaCharacters(members);
                return new ToolFamilyReport(f.Id, members.Count, chars, chars / RequestSize.CharactersPerToken, chars <= ToolFamilies.SchemaBudgetCharacters);
            })
            .ToList();
        var owners = tools.ToDictionary(t => t.Name, t => ToolFamilies.All.Count(f => f.Owns(t.Name)));
        return new ToolCatalogSnapshot(
            reports,
            [.. owners.Where(o => o.Value == 0).Select(o => o.Key)],
            [.. owners.Where(o => o.Value > 1).Select(o => o.Key)],
            tools.Count,
            ToolFamilies.SchemaCharacters(tools));
    }

    /// <summary>Family ids with counts and sizes only: safe to log.</summary>
    public string ToLine() =>
        "tool catalog: " + string.Join(", ", Families.Select(f => $"{f.FamilyId} {f.ToolCount} tools {f.SchemaCharacters} chars{(f.FitsBudget ? string.Empty : " OVER BUDGET")}"))
        + $"; total {TotalTools} tools {TotalSchemaCharacters} chars; unclassified {Orphans.Count}; shared {Duplicates.Count}";
}

/// <summary>
/// The recent conversation that goes to the model: always the system prompt, then the latest whole turns that fit the budget. A turn
/// (a user message and everything the model and the tools did for it) is kept or dropped as a unit, so a tool call never loses its
/// result and a message is never cut in the middle. The newest turn is always kept.
/// </summary>
public static class HistoryWindow
{
    public const int BudgetCharacters = 6000;

    public static ChatMessage[] Recent(IReadOnlyList<ChatMessage> history, int budget = BudgetCharacters)
    {
        if (history.Count <= 1)
        {
            return [.. history];
        }

        var starts = new List<int>();
        for (var i = 1; i < history.Count; i++)
        {
            if (history[i].Role == ChatRole.User)
            {
                starts.Add(i);
            }
        }

        var from = history.Count;
        var used = 0;
        for (var t = starts.Count - 1; t >= 0; t--)
        {
            var end = t == starts.Count - 1 ? history.Count : starts[t + 1];
            var size = 0;
            for (var i = starts[t]; i < end; i++)
            {
                size += history[i].Content?.Length ?? 0;
            }

            if (from != history.Count && used + size > budget)
            {
                break;
            }

            used += size;
            from = starts[t];
        }

        return [history[0], .. history.Skip(Math.Min(from, history.Count))];
    }
}
