using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.Brain;

/// <summary>
/// The instant path for the trivial Control Expansion commands (media keys, listing audio devices, display and network status, tabs,
/// downloads). Same rules as the rest of the instant path: fully anchored patterns over a folded utterance, fail closed, one existing
/// typed tool call, no authority of their own. The tool decides risk, approval and execution.
/// </summary>
public static class LocalControlIntents
{
    private static readonly List<(Regex Pattern, Func<bool, LocalIntent> Build)> Rules = Create();

    // ---- browser navigation: matched on the cleaned ORIGINAL text, because folding would damage an address ("https://" loses its colon).
    private static readonly Regex OpenRx = new(
        @"^(?:افتح|افتحلي|open|launch|visit|go to|navigate to|browse to|(?:امشي|روح|وديني|خش)(?: (?:ل|الي|علي|للموقع|للصفحه|to))?)(?: (?:ال)?(?:موقع|صفحه|site|website|page))? (?<rest>\S.*)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NewTabRx = new(
        @"^(?<target>.+?) (?:في|فى|in|on|ب)(?: a)? (?:(?:علامه تبويب|تبويب|تاب|new tab|tab)(?: (?:جديد|جديده|جديدة|new))?|(?:جديد|جديده) (?:تاب|تبويب))$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex DomainRx = new(
        @"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?<tld>[a-z]{2,24})(?::\d{1,5})?(?:/\S*)?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // A trailing "extension" that is really a file type: "example.org.txt" is a file, not a site.
    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "png", "jpg", "jpeg", "gif", "bmp", "svg", "zip", "rar", "exe", "msi",
        "bat", "cmd", "ps1", "md", "csv", "json", "xml", "log", "mp3", "mp4", "mkv", "avi", "wav", "py", "js", "cs", "ini", "cfg", "dll", "lnk",
        "html", "htm", "iso", "tmp", "bak", "yml", "yaml", "sql", "db",
    };

    private static readonly HashSet<string> UnsafeSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "file", "javascript", "data", "chrome", "edge", "about", "vbscript", "ftp", "view-source",
    };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["google"] = "https://www.google.com", ["جوجل"] = "https://www.google.com", ["قوقل"] = "https://www.google.com", ["غوغل"] = "https://www.google.com",
        ["youtube"] = "https://www.youtube.com", ["يوتيوب"] = "https://www.youtube.com", ["يوتوب"] = "https://www.youtube.com",
        ["github"] = "https://github.com", ["جيتهاب"] = "https://github.com", ["جيتهب"] = "https://github.com",
    };

    /// <summary>Removes direction marks, emoji, bullets and trailing punctuation; folds the words but never an address.</summary>
    private static string Prepare(string utterance)
    {
        var cleaned = new System.Text.StringBuilder(utterance.Length);
        foreach (var c in utterance)
        {
            var category = char.GetUnicodeCategory(c);
            if (category == System.Globalization.UnicodeCategory.Format || c is >= '︀' and <= '️')
            {
                continue;
            }

            cleaned.Append(category is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Surrogate
                or System.Globalization.UnicodeCategory.OtherSymbol or System.Globalization.UnicodeCategory.ModifierSymbol
                or System.Globalization.UnicodeCategory.PrivateUse ? ' ' : c);
        }

        var tokens = cleaned.ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
        while (tokens.Count > 0 && tokens[0] is "-" or "•" or "*" or "–" or "—")
        {
            tokens.RemoveAt(0);
        }

        char[] tail = ['؟', '?', '!', '،', ',', '؛', ';', '.', ':', '"', '\''];
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            tokens[i] = token.Contains('.') || token.Contains("://") || token.Contains(':')
                ? token.TrimEnd(tail).TrimStart('"', '\'')
                : LocalIntentRouter.Fold(token);
        }

        return string.Join(' ', tokens.Where(t => t.Length > 0));
    }

    /// <summary>The address to open for one token, or null when it is not clearly an address (a file name, a path, plain text).</summary>
    private static string? AddressOf(string token)
    {
        if (token.Contains('\\') || token.Contains('/') && !token.Contains("://") && !DomainRx.IsMatch(token))
        {
            return null;
        }

        if (Aliases.TryGetValue(LocalIntentRouter.Fold(token), out var alias))
        {
            return alias;
        }

        if (token.Contains("://"))
        {
            var scheme = token[..token.IndexOf("://", StringComparison.Ordinal)];
            return scheme.Equals("http", StringComparison.OrdinalIgnoreCase) || scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || UnsafeSchemes.Contains(scheme)
                ? token
                : null;
        }

        var colon = token.IndexOf(':');
        if (colon > 0 && UnsafeSchemes.Contains(token[..colon]))
        {
            // "javascript:x", "about:blank": handed to the tool, whose policy refuses them in the owner's language.
            return token;
        }

        return DomainRx.Match(token) is { Success: true } match && !FileExtensions.Contains(match.Groups["tld"].Value) ? "https://" + token : null;
    }

    /// <summary>"افتح example.org", "open example.com in a new tab", "go to github.com": one browser_do call, no model.</summary>
    public static LocalIntent? TryBrowser(string utterance)
    {
        var arabic = utterance.Any(c => c is >= '؀' and <= 'ۿ');
        var text = Prepare(utterance);
        if (text.Length == 0 || text.Length > 200 || OpenRx.Match(text) is not { Success: true } open)
        {
            return null;
        }

        var rest = open.Groups["rest"].Value.Trim();
        var newTab = false;
        if (NewTabRx.Match(rest) is { Success: true } tab)
        {
            rest = tab.Groups["target"].Value.Trim();
            newTab = true;
        }

        // Exactly one address and nothing else: "open file example.org.txt" or "open the report example.org" are not navigation.
        if (rest.Contains(' ') || AddressOf(rest) is not { } url)
        {
            return null;
        }

        var arguments = JsonSerializer.Serialize(new Dictionary<string, string> { ["action"] = newTab ? "new_tab" : "open", ["url"] = url });
        return new LocalIntent(newTab ? "browser.new_tab" : "browser.open", "browser_do", arguments, result => SayOpened(result, arabic, url));
    }

    private static string SayOpened(ToolResult result, bool arabic, string url)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        var shown = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
        return arabic ? $"فتحت {shown}." : $"Opened {shown}.";
    }

    private static string SayPage(ToolResult result, bool arabic)
    {
        if (!result.Success)
        {
            return arabic ? "ما في صفحة مفتوحة في متصفح JARVIS. قول لي افتح موقع أولاً." : "No page is open in the JARVIS browser. Ask me to open a site first.";
        }

        using var document = Parse(result);
        if (document is null || !document.RootElement.TryGetProperty("text", out var text))
        {
            return arabic ? "ما قدرتش أقرأ الصفحة." : "I couldn't read the page.";
        }

        var body = (text.GetString() ?? string.Empty).Trim();
        var title = document.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
        if (body.Length > 700)
        {
            body = body[..700] + "…";
        }

        return (string.IsNullOrWhiteSpace(title) ? string.Empty : title + "\n") + (body.Length > 0 ? body : arabic ? "(الصفحة فارغة)" : "(the page is empty)");
    }

    // ---- software management reads (winget): search, installed, upgradable, info. Mutations are never routed here.
    private const string Winget = "(?:winget|وينجت|وينقت)";

    private static readonly Regex SearchRx = new(
        @"^(?:(?:دورلي|دور|ابحث|ابحثلي|شوف|لقالي|لاقيلي|search|find|look up|lookup)(?: لي)?(?: (?:علي|عن|for|about))? (?<q>.+?) (?:في|ب|من|on|in|with|using|عبر|at) " + Winget + @"|هل (?<q2>.+?) (?:موجود|موجوده|متوفر|متوفره|متاح|available|exists?)(?: (?:في|on|in))? " + Winget + ")$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex InfoRx = new(
        @"^(?:عطيني|اعطيني|ورايني|وريني|شوف|اعرض|give me|show me|show|get)(?: لي)? (?:معلومات|تفاصيل|info|information|details)(?: (?:علي|عن|about|on|for|of))? (?<q>.+?) (?:من|في|from|in|on|with) " + Winget + "$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex InstalledRx = new(
        @"^(?:(?:شن|شنو|ايش|وش|ما|شوف|اعرض|وريني)(?: هي| هو)?(?: لي)? (?:ال)?(?:برامج|تطبيقات|بكجات) (?:(?:اللي|الي) )?(?:ال)?(?:مثبته|منصبه|مثبتين)(?: (?:علي|في) (?:ال)?(?:جهاز|كمبيوتر|لابتوب))?|list (?:the )?installed (?:apps|applications|programs|packages|software)|(?:show|what) installed (?:apps|packages|software)|installed (?:apps|packages|software)|what (?:apps|software|programs|packages) are installed)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex UpgradableRx = new(
        @"^(?:(?:شن|شنو|ايش|وش|ما|شوف|اعرض|وريني)(?: هي| هو)?(?: لي)? (?:ال)?(?:برامج|تطبيقات|بكجات) (?:(?:اللي|الي|التي) )?(?:تحتاج|تبي|تبغي|محتاجه|عندها|فيها) (?:ال)?(?:تحديث|تحديثات|update|updates)|list (?:the )?upgrad(?:e)?able (?:apps|applications|programs|packages|software)|(?:what|which) (?:apps|applications|packages|programs|software) (?:need|needs|have|has) (?:an? )?(?:updates?|upgrades?)|(?:apps|packages|software) (?:needing|that need) (?:updates?|upgrades?)|available (?:updates|upgrades))$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex QueryRx = new(@"^[\p{L}\p{N}][\p{L}\p{N} ._+\-]{0,59}$", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> NotPackageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "msi", "bat", "cmd", "ps1", "zip", "rar", "7z", "msix", "appx", "dll", "lnk", "txt", "reg", "sh", "vbs",
    };

    /// <summary>A product or package name only: no path, URL, installer file, switch or shell fragment.</summary>
    private static bool IsPackageName(string text)
    {
        if (!QueryRx.IsMatch(text) || text.Contains("..", StringComparison.Ordinal) || text.Split(' ').Length > 5
            || text.Split(' ').Any(w => w.StartsWith('-') || w.StartsWith('/')))
        {
            return false;
        }

        var dot = text.LastIndexOf('.');
        return dot < 0 || !NotPackageExtensions.Contains(text[(dot + 1)..]);
    }

    /// <summary>"دورلي على VLC في winget", "list installed apps": one read-only software tool call, no model.</summary>
    public static LocalIntent? TrySoftware(string utterance)
    {
        var arabic = utterance.Any(c => c is >= '؀' and <= 'ۿ');
        var text = Prepare(utterance);
        if (text.Length == 0 || text.Length > 160 || !text.Contains("winget", StringComparison.OrdinalIgnoreCase)
            && !InstalledRx.IsMatch(text) && !UpgradableRx.IsMatch(text))
        {
            return null;
        }

        if (InstalledRx.IsMatch(text))
        {
            return new LocalIntent("software.installed", "software_list", "{\"scope\":\"installed\"}", r => SayPackages(r, arabic, false));
        }

        if (UpgradableRx.IsMatch(text))
        {
            return new LocalIntent("software.upgradable", "software_list", "{\"scope\":\"upgradable\"}", r => SayPackages(r, arabic, true));
        }

        if (InfoRx.Match(text) is { Success: true } info && info.Groups["q"].Value.Trim() is var name && IsPackageName(name))
        {
            return new LocalIntent("software.info", "software_info", JsonSerializer.Serialize(new Dictionary<string, string> { ["id"] = name }), r => SayInfo(r, arabic));
        }

        if (SearchRx.Match(text) is { Success: true } search)
        {
            var query = (search.Groups["q"].Success ? search.Groups["q"].Value : search.Groups["q2"].Value).Trim();
            if (IsPackageName(query))
            {
                return new LocalIntent("software.search", "software_search", JsonSerializer.Serialize(new Dictionary<string, string> { ["query"] = query }), r => SayPackages(r, arabic, false, query));
            }
        }

        return null;
    }

    private static string SayPackages(ToolResult result, bool arabic, bool upgradable, string? query = null)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        if (document is null || !document.RootElement.TryGetProperty("packages", out var packages) || packages.GetArrayLength() == 0)
        {
            return query is not null
                ? arabic ? $"ما لقيت \"{query}\" في winget." : $"I found nothing for \"{query}\" in winget."
                : upgradable ? arabic ? "كل البرامج محدثة." : "Everything is up to date."
                : arabic ? "ما لقيت برامج." : "No packages found.";
        }

        var lines = packages.EnumerateArray().Take(10).Select(p =>
        {
            var name = p.TryGetProperty("name", out var n) ? n.GetString() : null;
            var id = p.TryGetProperty("id", out var i) ? i.GetString() : null;
            var version = p.TryGetProperty("version", out var v) ? v.GetString() : null;
            var available = p.TryGetProperty("available", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            return $"• {name} — {id} ({version}{(available is null ? string.Empty : " → " + available)})";
        });
        var total = packages.GetArrayLength();
        var head = query is not null
            ? arabic ? $"نتائج \"{query}\" في winget:" : $"winget results for \"{query}\":"
            : upgradable ? arabic ? $"برامج تحتاج تحديث ({total}):" : $"Packages with updates ({total}):"
            : arabic ? $"البرامج المثبتة ({total}):" : $"Installed packages ({total}):";
        var more = total > 10 ? (arabic ? $"\n… و{total - 10} أخرى" : $"\n… and {total - 10} more") : string.Empty;
        return head + "\n" + string.Join("\n", lines) + more;
    }

    private static string SayInfo(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        if (document is null)
        {
            return arabic ? "ما قدرتش أقرأ المعلومات." : "I couldn't read the package details.";
        }

        string? Field(string name) => document.RootElement.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        var parts = new[] { Field("version") is { } v ? (arabic ? "الإصدار: " : "Version: ") + v : null, Field("publisher") is { } p ? (arabic ? "الناشر: " : "Publisher: ") + p : null, Field("description") }
            .Where(x => !string.IsNullOrWhiteSpace(x));
        return string.Join("\n", parts);
    }

    // ---- display / network / audio topics: a leading question word plus the subject, with every change-or-other-intent word excluded.
    private static readonly HashSet<string> Leads = new(StringComparer.Ordinal)
    {
        "شن", "شنو", "ايش", "وش", "ما", "هل", "اعرض", "وريني", "شوف", "list", "show", "what", "which", "is", "whats", "what's", "how", "are", "do",
        "جرب", "اختبر", "test", "check", "am", "my",
    };

    private static readonly HashSet<string> TestVerbs = new(StringComparer.Ordinal) { "جرب", "اختبر", "test", "check" };

    // Words that make the sentence something else: open, write, search, change, play, a file, a meaning. Any one of them rules the topic out.
    private static readonly HashSet<string> Blockers = new(StringComparer.Ordinal)
    {
        "افتح", "اكتب", "ابحث", "دور", "دورلي", "search", "google", "note", "downloads", "معني", "meaning", "open", "set", "change", "غير", "خلي",
        "ظبط", "اجعل", "حط", "switch", "بدل", "disable", "enable", "اطفي", "طفي", "turn", "use", "اضغط", "press", "type", "install", "حمل",
        "تطبيق", "برنامج", "ملف", "app", "file", "folder", "مجلد", "شغل", "وقف", "duplicate", "extend", "rotate", "primary_set",
    };

    private static readonly Regex StatusRx = new(
        @"^(?:هل )?(?:ال)?(?:نت|انترنت|شبكه|internet|network) (?:شغال|شغاله|يعمل|متصل|موجود|working|connected|on|up)$|^هل عندي (?:ال)?(?:نت|انترنت)$|^هل (?:في|فيه|فيها) (?:ال)?(?:نت|انترنت)$|^(?:do i have|am i (?:connected to|on)) (?:the )?(?:internet|net)$|^am i online$|^(?:(?:شن|شنو|ايش|وش|ما)(?: هي| هو)? )?حاله (?:ال)?(?:نت|انترنت|شبكه)$|^is (?:the )?(?:internet|network|connection) (?:working|connected|up|on)$|^(?:internet|network) status$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // The static Regex cache holds only a few patterns; these topic patterns are built once and kept (interpreted, no JIT cost).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> TopicPatterns = new(StringComparer.Ordinal);

    private static readonly Regex SecretRx = new(
        @"password|passcode|passwd|\bpin\b|كلمه? (?:ال)?(?:سر|مرور)|كلمة (?:ال)?(?:سر|مرور)|باسورد|رمز",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static List<string> Tokens(string folded) =>
        [.. folded.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "ال").Select(t => t.Length > 3 && t.StartsWith("ال", StringComparison.Ordinal) ? t[2..] : t)];

    private static LocalIntent? TryTopic(string folded, bool arabic)
    {
        var tokens = Tokens(folded);
        var text = string.Join(' ', tokens);
        if (tokens.Count == 0 || tokens.Count > 9 || text.Contains('.') || text.Contains('\\') || text.Contains('/') || tokens.Any(Blockers.Contains))
        {
            return null;
        }

        if (StatusRx.IsMatch(text))
        {
            return new LocalIntent("network.status", "network_status", "{}", r => SayNetwork(r, arabic));
        }

        if (!Leads.Contains(tokens[0]))
        {
            return null;
        }

        bool Has(string pattern) => TopicPatterns.GetOrAdd(pattern, p => new Regex(p, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)).IsMatch(text);
        var testing = TestVerbs.Contains(tokens[0]);

        // Network details.
        var wifi = Has(@"واي ?فاي|wi-?fi|wifi");
        if (wifi && Has(@"اسم|الحالي|الحاليه|حالي|حاليه|current|name|ssid|connected to|متصل|which") && !Has(@"حاله|status|\bon\b|\boff\b|شغال|working|enabled"))
        {
            return new LocalIntent("network.ssid", "network_status", "{}", r => SayWifi(r, arabic));
        }

        if (Has(@"\bip\b|اي بي|ايبي"))
        {
            return new LocalIntent("network.ip", "network_status", "{}", r => SayAdapterField(r, arabic, "ipv4", arabic ? "عنوان IP" : "IP address"));
        }

        if (Has(@"gateway|بوابه|قيتواي|جيتواي"))
        {
            return new LocalIntent("network.gateway", "network_status", "{}", r => SayAdapterField(r, arabic, "gateway", "Gateway"));
        }

        if (Has(@"\bdns\b|دي ان اس"))
        {
            return testing
                ? new LocalIntent("network.dns.test", "network_test", "{\"kind\":\"dns\",\"target\":\"example.org\"}", r => SayDnsTest(r, arabic))
                : new LocalIntent("network.dns", "network_status", "{}", r => SayAdapterField(r, arabic, "dns", "DNS"));
        }

        if (testing && Has(@"نت|انترنت|اتصال|internet|connectivity|connection|network|شبكه"))
        {
            return new LocalIntent("network.reach", "network_test", "{\"kind\":\"reach\",\"target\":\"https://example.org\"}", r => SayReach(r, arabic));
        }

        // Audio devices.
        if (Has(@"اجهزه صوت|audio devices?|sound devices?|سماعات|سماعه|مايك|مايكات|ميكروفون|ميكروفونات|speakers?|microphones?|\bmics?\b|playback|recording|default output|default input"))
        {
            return new LocalIntent("audio.devices", "audio_devices", "{}", r => SayAudio(r, arabic));
        }

        // Displays.
        // "ضي الشاشة" / "سطوع الشاشة" is the brightness control, not the display list.
        if (Has(@"شاشات|شاشه|monitors?|displays?|مونيتور|ديسبلاي|ريزلوشن|resolution|معدل تحديث|refresh|دقه") && !Has(@"ضي|ضيا|ضوء|سطوع|اضاءه|brightness"))
        {
            return new LocalIntent("display.status", "display_status", "{}", r => SayDisplay(r, arabic));
        }

        return null;
    }

    private static string SayWifi(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        if (document is not null && document.RootElement.TryGetProperty("wifi", out var wifi) && wifi.TryGetProperty("network", out var n)
            && n.ValueKind == JsonValueKind.String)
        {
            return arabic ? $"متصل بالواي فاي: {n.GetString()}." : $"Connected to Wi-Fi: {n.GetString()}.";
        }

        return arabic ? "غير متصل بأي شبكة واي فاي." : "Not connected to any Wi-Fi network.";
    }

    private static string SayAdapterField(ToolResult result, bool arabic, string field, string label)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        var lines = new List<string>();
        if (document is not null && document.RootElement.TryGetProperty("adapters", out var adapters))
        {
            foreach (var adapter in adapters.EnumerateArray())
            {
                if (!adapter.TryGetProperty("status", out var status) || status.GetString() != "up" || !adapter.TryGetProperty(field, out var value))
                {
                    continue;
                }

                var shown = value.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", value.EnumerateArray().Select(v => v.GetString()))
                    : value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (string.IsNullOrWhiteSpace(shown) || shown.StartsWith("169.254.", StringComparison.Ordinal))
                {
                    continue;
                }

                lines.Add($"{label}: {shown} ({adapter.GetProperty("name").GetString()})");
            }
        }

        return lines.Count > 0 ? string.Join("\n", lines) : arabic ? "ما في اتصال نشط بيانات." : "No active connection reports that.";
    }

    private static string SayDnsTest(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        var root = document?.RootElement;
        var ok = root?.TryGetProperty("resolved", out var r) == true && r.ValueKind == JsonValueKind.True;
        var ms = root?.TryGetProperty("ms", out var m) == true && m.ValueKind == JsonValueKind.Number ? m.GetInt64() : 0;
        return ok ? (arabic ? $"DNS شغال ({ms} ms)." : $"DNS works ({ms} ms).") : arabic ? "DNS ما قدر يحل الاسم." : "DNS could not resolve the name.";
    }

    private static string SayReach(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        var root = document?.RootElement;
        var ok = root?.TryGetProperty("reachable", out var r) == true && r.ValueKind == JsonValueKind.True;
        var ms = root?.TryGetProperty("ms", out var m) == true && m.ValueKind == JsonValueKind.Number ? m.GetInt64() : 0;
        return ok ? (arabic ? $"النت شغال ({ms} ms)." : $"The internet works ({ms} ms).") : arabic ? "ما قدرت أوصل للنت." : "I couldn't reach the internet.";
    }

    // ---- safe input fallback: "اكتب 7*6 في Calculator واضغط Enter" is one typed action (type, then one allowed key) for one window.
    private static readonly Regex TypeRx = new(
        @"^(?:اكتب|اكتبلي|type|write)(?: لي)? (?<text>.+?) (?:في|فى|ب|in|into|on|inside) (?<app>[^\s.\\/:]+(?: (?!(?:and|then|وبعدين|بعدين|ثم|واضغط|اضغط|press|hit|و)(?: |$))[^\s.\\/:]+)?)(?: (?:و|ثم|and|then|وبعدين|بعدين)?\s?(?:و?اضغط|press|hit) (?:زر )?(?<key>\S+))?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex KeyRx = new(
        @"^(?:اضغط|press|hit)(?: زر)? (?<key>\S+) (?:في|فى|in|on) (?<app>[^\s.\\/:]+(?: (?!(?:and|then|وبعدين|بعدين|ثم|واضغط|اضغط|press|hit|و)(?: |$))[^\s.\\/:]+)?)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static string? KeyName(string raw) => LocalIntentRouter.Fold(raw.Trim('"', '\'')) switch
    {
        "enter" or "انتر" or "ادخل" or "return" => "Enter",
        "escape" or "esc" or "اسكيب" => "Escape",
        "tab" or "تاب" => "Tab",
        "up" or "فوق" => "Up",
        "down" or "تحت" => "Down",
        "left" or "يسار" => "Left",
        "right" or "يمين" => "Right",
        "backspace" => "Backspace",
        "delete" or "del" => "Delete",
        "space" or "سبيس" => "Space",
        "home" => "Home",
        "end" => "End",
        "pageup" => "PageUp",
        "pagedown" => "PageDown",
        _ => null,
    };

    /// <summary>The input-fallback grammar. Text keeps its case and symbols; the application is resolved to a window by the tool, never here.</summary>
    public static LocalIntent? TryInput(string utterance)
    {
        var arabic = utterance.Any(c => c is >= '؀' and <= 'ۿ');
        var text = PrepareRaw(utterance);
        if (text.Length == 0 || text.Length > 400)
        {
            return null;
        }

        // Secrets are never typed by JARVIS: such a request is not a local command (the model explains, the policy would refuse anyway).
        if (SecretRx.IsMatch(text))
        {
            return null;
        }

        if (KeyRx.Match(text) is { Success: true } keyOnly && KeyName(keyOnly.Groups["key"].Value) is { } onlyKey)
        {
            var arguments = JsonSerializer.Serialize(new Dictionary<string, string> { ["action"] = "key", ["window"] = keyOnly.Groups["app"].Value.Trim(), ["key"] = onlyKey });
            return new LocalIntent("input.key", "input_fallback", arguments, r => Done(r, arabic));
        }

        if (TypeRx.Match(text) is not { Success: true } type)
        {
            return null;
        }

        var typed = type.Groups["text"].Value.Trim().Trim('"', '“', '”', '\'');
        string? key = null;
        if (type.Groups["key"].Success)
        {
            key = KeyName(type.Groups["key"].Value);
            if (key is null)
            {
                return null;
            }
        }

        if (typed.Length == 0 || typed.Length > 300)
        {
            return null;
        }

        var args = new Dictionary<string, string> { ["action"] = "type", ["window"] = type.Groups["app"].Value.Trim(), ["text"] = typed };
        if (key is not null)
        {
            args["key"] = key;
        }

        return new LocalIntent("input.type", "input_fallback", JsonSerializer.Serialize(args), r => Done(r, arabic));
    }

    /// <summary>Like <see cref="Prepare"/> but keeps every word as written (the text to type must not be folded).</summary>
    private static string PrepareRaw(string utterance)
    {
        var cleaned = new System.Text.StringBuilder(utterance.Length);
        foreach (var c in utterance)
        {
            var category = char.GetUnicodeCategory(c);
            if (category == System.Globalization.UnicodeCategory.Format || c is >= '︀' and <= '️')
            {
                continue;
            }

            cleaned.Append(category is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Surrogate
                or System.Globalization.UnicodeCategory.OtherSymbol or System.Globalization.UnicodeCategory.ModifierSymbol
                or System.Globalization.UnicodeCategory.PrivateUse ? ' ' : c);
        }

        var tokens = cleaned.ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
        while (tokens.Count > 0 && tokens[0] is "-" or "•" or "*" or "–" or "—")
        {
            tokens.RemoveAt(0);
        }

        if (tokens.Count > 0)
        {
            tokens[^1] = tokens[^1].TrimEnd('؟', '?', '!', '،', ',', '؛', ';');
        }

        return string.Join(' ', tokens.Where(t => t.Length > 0));
    }

    public static LocalIntent? TryMatch(string folded, bool arabic)
    {
        if (TryTopic(folded, arabic) is { } topic)
        {
            return topic;
        }

        foreach (var (pattern, build) in Rules)
        {
            if (pattern.IsMatch(folded))
            {
                return build(arabic);
            }
        }

        return null;
    }

    private static List<(Regex, Func<bool, LocalIntent>)> Create()
    {
        var rules = new List<(Regex, Func<bool, LocalIntent>)>();
        void Add(string pattern, Func<bool, LocalIntent> build) =>
            rules.Add((new Regex("^(?:" + pattern + ")$", RegexOptions.CultureInvariant), build));

        const string Thing = "(?:music|media|song|track|playback|الموسيقي|موسيقي|الاغنيه|اغنيه|الميديا|ميديا|المقطع|مقطع|التشغيل)";

        Add($"(?:pause(?: the)?(?: {Thing})?|stop(?: the)? (?:music|song)|وقف {Thing}|ايقاف مؤقت|وقف مؤقت)",
            ar => Media("media.pause", "pause", ar));
        Add($"(?:play|resume(?: the)?(?: {Thing})?|continue(?: the)? {Thing}|play(?: the)? {Thing}|كمل {Thing}|شغل {Thing}|كمل التشغيل)",
            ar => Media("media.play", "play", ar));
        Add(@"(?:next|next (?:song|track)|skip|skip(?: the)? (?:song|track)|(?:ال)?اغنيه (?:ال)?(?:التاليه|الجايه|اللي بعدها|الي بعدها)|(?:اللي|الي) بعدها|التالي|غير الاغنيه)",
            ar => Media("media.next", "next", ar));
        Add(@"(?:previous|previous (?:song|track)|go back(?: a| one)? (?:song|track)|(?:ال)?اغنيه (?:ال)?(?:السابقه|اللي قبلها|الي قبلها)|(?:اللي|الي) قبلها|السابق|رجع الاغنيه)",
            ar => Media("media.previous", "previous", ar));
        Add(@"(?:what'?s playing|what is playing|whats playing|what song is this|now playing|(?:شن|شنو|ايش|وش) (?:ال)?(?:يشتغل|اغنيه (?:الي )?(?:تشتغل|شغاله)))",
            ar => new LocalIntent("media.status", "media_status", "{}", r => SayMedia(r, ar)));
        Add(@"(?:(?:list|show)(?: me)?(?: the)?(?: my)? (?:audio|sound) devices|(?:audio|sound) devices|(?:اعرض|وريني|اظهر)(?: لي)? (?:ال)?اجهزه (?:ال)?صوت|اجهزه (?:ال)?صوت)",
            ar => new LocalIntent("audio.devices", "audio_devices", "{}", r => SayAudio(r, ar)));
        Add(@"(?:(?:display|monitor|screen)(?: status| info| settings)?|(?:what is|whats|show|check)(?: my| the)?(?: current)?(?: screen| display)? resolution|(?:screen|display) resolution|resolution|(?:شن|ايش|ما)(?: هي| هو)? (?:ال)?دقه (?:ال)?شاشه|دقه (?:ال)?شاشه|حاله (?:ال)?شاشه|معلومات (?:ال)?شاشه)",
            ar => new LocalIntent("display.status", "display_status", "{}", r => SayDisplay(r, ar)));
        Add(@"(?:network|internet|connection|network status|internet status|(?:is )?(?:the )?internet (?:working|connected|on)|am i online|am i connected|(?:شن|ايش|ما) حاله (?:ال)?(?:شبكه|انترنت|نت)|حاله (?:ال)?(?:شبكه|انترنت|نت)|هل (?:ال)?(?:انترنت|نت|شبكه) (?:شغال|شغاله|يعمل|موجود))",
            ar => new LocalIntent("network.status", "network_status", "{}", r => SayNetwork(r, ar)));
        Add(@"(?:(?:list|show)(?: me)?(?: the)?(?: my)?(?: browser)?(?: open)? tabs|(?:what|which) tabs(?: are)?(?: open)?|open tabs|tabs|(?:اعرض|وريني|اظهر|شن|ايش|ما)(?: هي| هو)?(?: لي)?(?: ال)?(?:تابات|تبويبات|صفحات (?:ال)?متصفح)(?: (?:ال)?مفتوحه)?|(?:ال)?(?:تابات|تبويبات)(?: المفتوحه)?)",
            ar => new LocalIntent("browser.tabs", "browser_tabs", "{}", r => SayTabs(r, ar)));
        Add(@"(?:(?:اقرا|اقراه|قرا|read)(?: لي)?(?: (?:ال)?(?:صفحه|موقع|page))(?: (?:الحاليه|دي|هذي|هذه|this|current))?|read (?:this|the|the current) page|what is on (?:the|this) page)",
            ar => new LocalIntent("browser.read", "browser_page", "{\"view\":\"text\"}", r => SayPage(r, ar)));
        Add(@"(?:downloads(?: status)?|(?:ال)?تحميلات(?: الحاليه)?|حاله (?:ال)?(?:تحميل|تنزيل)(?:ات)?)",
            ar => new LocalIntent("downloads.status", "downloads_status", "{}", r => SayDownloads(r, ar)));
        return rules;
    }

    private static LocalIntent Media(string name, string action, bool arabic) =>
        new(name, "media_control", "{\"action\":\"" + action + "\"}", result => Done(result, arabic));

    private static JsonDocument? Parse(ToolResult result)
    {
        try
        {
            return JsonDocument.Parse(result.Content);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ErrorText(ToolResult result, bool arabic)
    {
        if (result.Success)
        {
            return null;
        }

        using var document = Parse(result);
        if (document is not null && document.RootElement.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } text)
        {
            return text;
        }

        return arabic ? "ما قدرتش أنفذ هذا الطلب." : "I couldn't do that.";
    }

    private static string Done(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        string? detail = null;
        if (document is not null && document.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String)
        {
            detail = d.GetString();
        }

        return detail is { Length: > 0 } ? detail : arabic ? "تم." : "Done.";
    }

    private static string SayMedia(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        if (document is null || !document.RootElement.TryGetProperty("sessions", out var sessions) || sessions.GetArrayLength() == 0)
        {
            return arabic ? "ما في شي يشتغل حالياً." : "Nothing is playing right now.";
        }

        var lines = sessions.EnumerateArray().Select(s =>
        {
            var app = s.TryGetProperty("app", out var a) ? a.GetString() : null;
            var title = s.TryGetProperty("title", out var t) ? t.GetString() : null;
            var artist = s.TryGetProperty("artist", out var r) ? r.GetString() : null;
            var status = s.TryGetProperty("status", out var st) ? st.GetString() : null;
            var what = string.Join(" — ", new[] { title, artist }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return $"{app}: {(what.Length > 0 ? what : (arabic ? "بدون عنوان" : "no title"))} ({status})";
        });
        return string.Join("\n", lines);
    }

    private static string SayAudio(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        if (document is null)
        {
            return arabic ? "ما قدرتش أقرأ أجهزة الصوت." : "I couldn't read the audio devices.";
        }

        string Group(string property)
        {
            if (!document.RootElement.TryGetProperty(property, out var items))
            {
                return string.Empty;
            }

            return string.Join(", ", items.EnumerateArray().Select(d =>
                (d.GetProperty("name").GetString() ?? "?") + (d.TryGetProperty("isDefault", out var def) && def.GetBoolean() ? (arabic ? " (الافتراضي)" : " (default)") : string.Empty)));
        }

        var playback = Group("playback");
        var recording = Group("recording");
        return arabic
            ? $"السماعات: {(playback.Length > 0 ? playback : "لا يوجد")}\nالميكروفون: {(recording.Length > 0 ? recording : "لا يوجد")}"
            : $"Speakers: {(playback.Length > 0 ? playback : "none")}\nMicrophones: {(recording.Length > 0 ? recording : "none")}";
    }

    private static string SayDisplay(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        if (document is null || !document.RootElement.TryGetProperty("displays", out var displays) || displays.GetArrayLength() == 0)
        {
            return arabic ? "ما لقيت شاشات." : "No displays found.";
        }

        var index = 0;
        var lines = displays.EnumerateArray().Select(d =>
        {
            index++;
            var primary = d.TryGetProperty("primary", out var p) && p.GetBoolean();
            var scaling = d.TryGetProperty("scalingPercent", out var s) && s.ValueKind == JsonValueKind.Number ? $", {s.GetInt32()}%" : string.Empty;
            return $"{(arabic ? "الشاشة" : "Display")} {index}{(primary ? (arabic ? " (الرئيسية)" : " (primary)") : string.Empty)}: "
                   + $"{d.GetProperty("width").GetInt32()}x{d.GetProperty("height").GetInt32()} @ {d.GetProperty("refreshHz").GetInt32()} Hz, {d.GetProperty("orientation").GetString()}{scaling}";
        });
        return string.Join("\n", lines);
    }

    private static string SayNetwork(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        if (document is null)
        {
            return arabic ? "ما قدرتش أقرأ حالة الشبكة." : "I couldn't read the network state.";
        }

        var root = document.RootElement;
        var online = root.TryGetProperty("online", out var o) && o.ValueKind == JsonValueKind.True;
        if (root.TryGetProperty("internet", out var internet) && internet.ValueKind == JsonValueKind.True)
        {
            return arabic ? "النت شغال." : "The internet is working.";
        }

        string? ssid = null;
        if (root.TryGetProperty("wifi", out var wifi) && wifi.TryGetProperty("network", out var n) && n.ValueKind == JsonValueKind.String)
        {
            ssid = n.GetString();
        }

        var parts = new List<string> { online ? (arabic ? "متصل بالشبكة." : "Connected to a network.") : (arabic ? "غير متصل بأي شبكة." : "Not connected to any network.") };
        if (ssid is { Length: > 0 })
        {
            parts.Add($"Wi-Fi: {ssid}.");
        }

        return string.Join(" ", parts);
    }

    private static string SayTabs(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        if (document is null || !document.RootElement.TryGetProperty("tabs", out var tabs) || tabs.GetArrayLength() == 0)
        {
            return arabic ? "المتصفح غير مفتوح أو لا توجد تابات." : "The browser isn't open, or has no tabs.";
        }

        var index = 0;
        return string.Join("\n", tabs.EnumerateArray().Select(t =>
        {
            index++;
            var active = t.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True ? "▶ " : string.Empty;
            return $"{active}{index}. {t.GetProperty("title").GetString()} — {t.GetProperty("url").GetString()}";
        }));
    }

    private static string SayDownloads(ToolResult result, bool arabic)
    {
        if (ErrorText(result, arabic) is { } error)
        {
            return error;
        }

        using var document = Parse(result);
        if (document is null || !document.RootElement.TryGetProperty("downloads", out var items) || items.GetArrayLength() == 0)
        {
            return arabic ? "لا توجد تحميلات." : "No downloads.";
        }

        return string.Join("\n", items.EnumerateArray().Take(8).Select(d =>
        {
            var percent = d.TryGetProperty("percent", out var p) && p.ValueKind == JsonValueKind.Number ? $" {p.GetInt32()}%" : string.Empty;
            return $"{d.GetProperty("file").GetString()} — {d.GetProperty("state").GetString()}{percent}";
        }));
    }
}
