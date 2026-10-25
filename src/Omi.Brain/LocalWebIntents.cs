using System.Text.Json;
using System.Text.RegularExpressions;

namespace Omi.Brain;

/// <summary>Tool names of the live-information tools (defined in the infrastructure; the router only needs the names).</summary>
public static class WebToolNames
{
    public const string Weather = "weather";
    public const string Price = "market_price";
    public const string News = "news_headlines";
    public const string Search = "web_search";
    public const string SetCity = "weather_set_city";
}

/// <summary>
/// Deterministic local recognition of the clear live-information requests in Arabic, Libyan Arabic and English: weather
/// ("شن الطقس في طرابلس", "weather in Dubai tomorrow"), prices of well-known currencies, coins and gold ("سعر الدولار", "bitcoin price"),
/// news ("اخبار اليوم") and web search ("search the web for ..."). Anything with extra words does not match and goes to the model, which
/// can call the same tools. Only the place, the asset or the query text goes into the arguments.
/// </summary>
internal static class LocalWebIntents
{
    private const string Ask = @"(?:(?:شن|شنو|ايش|وش|شو|كيف|كيفك) (?:هو |هي |هوا |هيا )?|عطيني |هات |وريني |ورني |اعرض |what s |what is |whats |show me |give me |tell me |how s |hows |how is )?";
    private const string Place = @"(?<p>[\p{L}][\p{L} ]{1,40}?)";
    private const string Day = @"(?:\s+(?<d>اليوم|غدا|بكره|بكرا|الاسبوع|today|tomorrow|this week|the week|week))?";
    private const string Now = @"(?:\s+(?:الان|الحين|توا|حاليا|now|right now|today|اليوم))?";

    // Only well-known assets are routed locally; anything else is left to the model.
    private const string Asset = @"(?:(?:ال)?(?:دولار|يورو|ذهب|بيتكوين|بتكوين|ايثريوم|ايثيريوم|تيثر|سولانا|ريبل|دينار ليبي|دينار تونسي|دينار كويتي|دينار|جنيه استرليني|جنيه مصري|ريال سعودي|ريال قطري|ريال|درهم|ليره تركيه|ليره)|bitcoin|ethereum|tether|solana|ripple|dogecoin|gold|dollars?|euros?|dinar|dirham|riyal|usd|eur|gbp|lyd|sar|aed|egp|try|tnd|kwd|qar|btc|eth|usdt|xau|sol|xrp|bnb|doge)";
    private const string Site = @"(?:ال)?(?:نت|انترنت|ويب|جوجل|قوقل)";

    private static readonly HashSet<string> NotPlaces = new(StringComparer.Ordinal) { "هنا", "here", "what", "whats", "how", "hows", "the", "is", "show", "give", "tell", "me", "a", "my", "today", "tomorrow", "week", "now", "this", "the", "اليوم", "غدا", "بكره", "بكرا", "الان", "الحين", "توا", "الاسبوع" };

    private static readonly (Regex Pattern, Func<Match, bool, LocalIntent?> Build)[] Rules = Build();

    private static (Regex, Func<Match, bool, LocalIntent?>)[] Build()
    {
        var rules = new List<(Regex, Func<Match, bool, LocalIntent?>)>();
        void Add(string pattern, Func<Match, bool, LocalIntent?> build) =>
            rules.Add((new Regex("^(?:" + pattern + ")$", RegexOptions.CultureInvariant | RegexOptions.Compiled), build));

        // ---- the owner's default city
        Add(@"(?:خلي|حط|اجعل|غير|بدل|احفظ) (?:ال)?مدينتي (?:(?:الي|الى|ل|هي) )?" + Place + @"|(?:set|change|make) my (?:default )?city (?:to |as )?" + Place,
            (m, ar) => PlaceOf(m) is { } place && !NotPlaces.Contains(place) ? Intent("weather.city", WebToolNames.SetCity, [("place", place)], ar) : null);

        // ---- weather
        Add($@"{Ask}(?:ال)?(?:طقس|جو)(?: (?:في|ب|ف|عند))? {Place}{Day}{Now}|(?:what s |whats |how s |hows |what is |how is )?the weather(?: like)?(?: in {Place})?{Day}|(?:what s |whats )?the forecast(?: for {Place})?{Day}|(?:weather|forecast)(?: (?:in|for|at))? {Place}{Day}|{Place} weather{Day}",
            WeatherIntent);
        Add($@"{Ask}(?:ال)?(?:طقس|جو){Day}{Now}|(?:weather|forecast){Day}",
            WeatherIntent);

        // ---- prices
        Add($@"{Ask}(?:سعر|اسعار|قيمه) (?<a>{Asset}){Now}|(?:كم|بكم|قديش|شحال) (?:سعر )?(?<a2>{Asset}){Now}|(?:what s |whats |what is |how much is |show me |give me |tell me )?(?:the )?(?:(?<a3>{Asset}) (?:exchange )?(?:price|rate)|(?:price|rate) of (?<a4>{Asset}))(?: now| today| right now)?|how much is (?:a |an |the |one )?(?<a5>{Asset})(?: now| today| right now)?",
            (m, ar) =>
            {
                var asset = new[] { "a", "a2", "a3", "a4", "a5" }.Select(n => m.Groups[n]).FirstOrDefault(g => g.Success)?.Value.Trim();
                return string.IsNullOrEmpty(asset) ? null : Intent("price.read", WebToolNames.Price, [("asset", asset)], ar);
            });

        // ---- news
        Add($@"{Ask}(?:ال)?(?:اخبار|اخر الاخبار|عناوين الاخبار)(?: (?:اليوم|الحين|توا|الان))?|(?:what s |whats |give me |show me |tell me )?(?:the )?(?:latest |today s |top )?(?:news|headlines)(?: today| now)?",
            (_, ar) => Intent("web.news", WebToolNames.News, [], ar));

        // ---- web search
        Add($@"(?:ابحث|دور|فتش|سرش|ابحثلي|دورلي)(?: لي)? (?:(?:في|ف|على|علي|ب) )?{Site} (?:عن |على |علي )?(?<q>.{{2,150}})|(?:ابحث|دور|فتش) عن (?<q2>.{{2,150}}?) (?:في|على|علي) {Site}|(?:search|look up) (?:the )?(?:web|internet|online)(?: for| about)? (?<q3>.{{2,150}})|(?:search|look up|google) (?<q4>.{{2,150}}?) (?:on the web|online|on the internet|on google)",
            (m, ar) =>
            {
                var q = new[] { "q", "q2", "q3", "q4" }.Select(n => m.Groups[n]).FirstOrDefault(g => g.Success)?.Value.Trim();
                return string.IsNullOrWhiteSpace(q) ? null : Intent("web.search", WebToolNames.Search, [("query", q)], ar);
            });
        return [.. rules];
    }

    public static LocalIntent? TryMatch(string utterance, bool arabic)
    {
        if (utterance.Length > 200 || !MayBeWeb(utterance))
        {
            return null;
        }

        var folded = Fold(utterance);
        foreach (var (pattern, build) in Rules)
        {
            if (pattern.Match(folded) is { Success: true } match && build(match, arabic) is { } intent)
            {
                return OriginalQuery(intent, utterance);
            }
        }

        return null;
    }

    // One cheap check keeps every other command on the instant path.
    private static bool MayBeWeb(string utterance)
    {
        var f = Fold(utterance);
        return new[] { "طقس", "جو ", "سعر", "اسعار", "قيمه", "بكم", "كم ", "قديش", "شحال", "اخبار", "عناوين", "مدينتي", "ابحث", "دور", "فتش", "سرش", "weather", "forecast", "price", "rate", "news", "headlines", "search", "look up", "how much", "my city", "my default city" }
            .Any(w => f.Contains(w, StringComparison.Ordinal));
    }

    private static string Fold(string utterance)
    {
        var plain = new string([.. utterance.Where(c => !((int)c is >= 0x064B and <= 0x065F or 0x0640 or 0x0670))]);
        var folded = LocalIntentRouter.Normalize(Regex.Replace(plain, @"\b(what|how|where|who)['’]s\b", "$1s", RegexOptions.IgnoreCase));
        return Regex.Replace(folded, @"\s+", " ").Trim();
    }

    // The search text goes out as the owner wrote it (case, spelling), not folded, when it can be found again in the original.
    private static LocalIntent OriginalQuery(LocalIntent intent, string utterance)
    {
        if (intent.Tool != WebToolNames.Search)
        {
            return intent;
        }

        using var document = JsonDocument.Parse(intent.ArgumentsJson);
        var folded = document.RootElement.GetProperty("query").GetString() ?? string.Empty;
        var raw = Regex.Replace(utterance.Trim(), @"\s+", " ");
        var index = raw.ToLowerInvariant().LastIndexOf(folded, StringComparison.Ordinal);
        var query = index >= 0 ? raw.Substring(index, folded.Length) : folded;
        return intent with { ArgumentsJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["query"] = query, ["lang"] = document.RootElement.GetProperty("lang").GetString() ?? "en" }) };
    }

    private static string? PlaceOf(Match m) => m.Groups["p"].Success ? m.Groups["p"].Value.Trim() : null;

    private static LocalIntent? WeatherIntent(Match m, bool arabic)
    {
        var place = PlaceOf(m);
        if (place is not null && (NotPlaces.Contains(place.Split(' ')[0]) || place.Split(' ').Length > 3))
        {
            return null;
        }

        var day = m.Groups["d"].Success ? m.Groups["d"].Value switch
        {
            "غدا" or "بكره" or "بكرا" or "tomorrow" => "tomorrow",
            "الاسبوع" or "this week" or "the week" or "week" => "week",
            _ => "today",
        } : "today";
        var args = new List<(string, string)> { ("day", day) };
        if (place is { Length: > 0 })
        {
            args.Add(("place", place));
        }

        return Intent("weather.read", WebToolNames.Weather, [.. args], arabic);
    }

    private static LocalIntent Intent(string name, string tool, (string Key, string Value)[] pairs, bool arabic)
    {
        var args = pairs.ToDictionary(p => p.Key, p => p.Value);
        args["lang"] = arabic ? "ar" : "en";
        return new LocalIntent(name, tool, JsonSerializer.Serialize(args), r => Say(r, arabic));
    }

    private static string Say(ToolResult result, bool arabic)
    {
        try
        {
            using var document = JsonDocument.Parse(result.Content);
            foreach (var key in new[] { "text", "error" })
            {
                if (document.RootElement.TryGetProperty(key, out var value) && value.GetString() is { Length: > 0 } sentence)
                {
                    return sentence;
                }
            }
        }
        catch (JsonException)
        {
            // Fall through.
        }

        return arabic ? "ما قدرتش أجيب المعلومة الحين." : "I couldn't get that right now.";
    }
}
