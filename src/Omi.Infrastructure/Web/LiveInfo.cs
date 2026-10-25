using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Omi.Infrastructure.Web;

/// <summary>One news source: a public RSS feed on an allow-listed host.</summary>
public sealed record NewsFeed(string Id, string Name, string Url);

/// <summary>One web search hit. Title and snippet are the page's text: shown, never interpreted.</summary>
public sealed record SearchHit(string Title, string Domain, string Snippet);

public sealed record SearchAnswer(string? Summary, IReadOnlyList<SearchHit> Hits);

/// <summary>The one web-search provider OMI uses. Only the query text is sent.</summary>
public interface IWebSearchProvider
{
    Task<SearchAnswer> SearchAsync(string query, int max, CancellationToken cancellationToken);
}

/// <summary>
/// Tavily (free tier, no card, an API key from the owner). The key is read at call time and never logged or returned; without it the
/// search says plainly that it is not configured.
/// </summary>
public sealed class TavilySearch(WebFetcher web, Func<string?> key) : IWebSearchProvider
{
    public const string KeyName = "TAVILY_API_KEY";
    private static readonly Uri Endpoint = new("https://api.tavily.com/search");

    public async Task<SearchAnswer> SearchAsync(string query, int max, CancellationToken cancellationToken)
    {
        if (key() is not { Length: > 0 } apiKey)
        {
            throw new LiveInfoException(
                "البحث في الويب مش مفعّل: ضيف مفتاح Tavily (TAVILY_API_KEY) في صفحة الإعدادات.",
                "Web search is not configured: add a Tavily key (TAVILY_API_KEY) on the Settings page.");
        }

        var body = JsonSerializer.Serialize(new { query, max_results = Math.Clamp(max, 1, 8), include_answer = true, search_depth = "basic" });
        return Parse(await web.PostJsonAsync(Endpoint, body, apiKey, cancellationToken).ConfigureAwait(false), max);
    }

    internal static SearchAnswer Parse(string json, int max)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var hits = new List<SearchHit>();
            if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in results.EnumerateArray().Take(Math.Clamp(max, 1, 8)))
                {
                    var title = WebText.Clean(Str(item, "title"), 140);
                    if (title.Length == 0)
                    {
                        continue;
                    }

                    hits.Add(new SearchHit(title, DomainOf(Str(item, "url")), WebText.Clean(Str(item, "content"), 220)));
                }
            }

            var summary = WebText.Clean(Str(root, "answer"), 500);
            return new SearchAnswer(summary.Length == 0 ? null : summary, hits);
        }
        catch (JsonException)
        {
            throw new LiveInfoException("رد البحث مش مفهوم.", "The search answer was not understood.");
        }
    }

    private static string Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static string DomainOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Host.Replace("www.", string.Empty, StringComparison.OrdinalIgnoreCase) : string.Empty;
}

/// <summary>
/// Weather (Open-Meteo, no key), exchange rates (open.er-api.com, no key, ~160 currencies including LYD, updated daily), crypto and gold
/// (CoinGecko public API, no key, rate-limited; gold is the PAX Gold token, which tracks one troy ounce) and news headlines (public RSS).
/// Every answer is a short plain sentence in the requested language, built only from numbers and bounded, cleaned text.
/// </summary>
public sealed class LiveInfo(WebFetcher web, IWebSearchProvider search, Func<string?> defaultCity)
{
    public const int MaxHeadlines = 8;
    private const double OunceGrams = 31.1034768;

    public static IReadOnlyList<NewsFeed> Feeds { get; } =
    [
        new("bbc_arabic", "BBC عربي", "https://feeds.bbci.co.uk/arabic/rss.xml"),
        new("bbc_world", "BBC World", "https://feeds.bbci.co.uk/news/world/rss.xml"),
        new("aljazeera", "Al Jazeera", "https://www.aljazeera.com/xml/rss/all.xml"),
    ];

    // Arabic city names the geocoder would resolve to the wrong country (طرابلس is Lebanon first): English name + country.
    private static readonly Dictionary<string, (string Name, string Country)> Cities = new(StringComparer.Ordinal)
    {
        ["طرابلس"] = ("Tripoli", "LY"), ["بنغازي"] = ("Benghazi", "LY"), ["مصراته"] = ("Misrata", "LY"), ["سبها"] = ("Sabha", "LY"),
        ["الزاويه"] = ("Zawiya", "LY"), ["زليتن"] = ("Zliten", "LY"), ["طبرق"] = ("Tobruk", "LY"), ["البيضاء"] = ("Al Bayda", "LY"),
        ["دبي"] = ("Dubai", "AE"), ["ابوظبي"] = ("Abu Dhabi", "AE"), ["الشارقه"] = ("Sharjah", "AE"), ["الرياض"] = ("Riyadh", "SA"),
        ["جده"] = ("Jeddah", "SA"), ["مكه"] = ("Mecca", "SA"), ["الدوحه"] = ("Doha", "QA"), ["الكويت"] = ("Kuwait City", "KW"),
        ["القاهره"] = ("Cairo", "EG"), ["تونس"] = ("Tunis", "TN"), ["اسطنبول"] = ("Istanbul", "TR"), ["لندن"] = ("London", "GB"),
        ["باريس"] = ("Paris", "FR"), ["روما"] = ("Rome", "IT"),
    };

    private static readonly Dictionary<string, string> Fiat = new(StringComparer.Ordinal)
    {
        ["دولار"] = "USD", ["الدولار"] = "USD", ["usd"] = "USD", ["dollar"] = "USD", ["dollars"] = "USD", ["us dollar"] = "USD",
        ["يورو"] = "EUR", ["اليورو"] = "EUR", ["eur"] = "EUR", ["euro"] = "EUR", ["euros"] = "EUR",
        ["جنيه استرليني"] = "GBP", ["استرليني"] = "GBP", ["gbp"] = "GBP", ["pound"] = "GBP", ["pounds"] = "GBP",
        ["دينار"] = "LYD", ["دينار ليبي"] = "LYD", ["الدينار"] = "LYD", ["lyd"] = "LYD", ["dinar"] = "LYD", ["libyan dinar"] = "LYD",
        ["ريال سعودي"] = "SAR", ["ريال"] = "SAR", ["sar"] = "SAR", ["riyal"] = "SAR", ["درهم"] = "AED", ["الدرهم"] = "AED", ["aed"] = "AED", ["dirham"] = "AED",
        ["جنيه مصري"] = "EGP", ["egp"] = "EGP", ["ليره تركيه"] = "TRY", ["ليره"] = "TRY", ["try"] = "TRY", ["lira"] = "TRY",
        ["دينار تونسي"] = "TND", ["tnd"] = "TND", ["دينار كويتي"] = "KWD", ["kwd"] = "KWD", ["ريال قطري"] = "QAR", ["qar"] = "QAR",
    };

    private static readonly Dictionary<string, (string Id, string Ar, string En)> Coins = new(StringComparer.Ordinal)
    {
        ["bitcoin"] = ("bitcoin", "بيتكوين", "Bitcoin"), ["btc"] = ("bitcoin", "بيتكوين", "Bitcoin"), ["بيتكوين"] = ("bitcoin", "بيتكوين", "Bitcoin"), ["بتكوين"] = ("bitcoin", "بيتكوين", "Bitcoin"),
        ["ethereum"] = ("ethereum", "إيثريوم", "Ethereum"), ["eth"] = ("ethereum", "إيثريوم", "Ethereum"), ["ايثريوم"] = ("ethereum", "إيثريوم", "Ethereum"), ["ايثيريوم"] = ("ethereum", "إيثريوم", "Ethereum"),
        ["usdt"] = ("tether", "تيثر", "Tether"), ["tether"] = ("tether", "تيثر", "Tether"), ["تيثر"] = ("tether", "تيثر", "Tether"),
        ["solana"] = ("solana", "سولانا", "Solana"), ["sol"] = ("solana", "سولانا", "Solana"), ["سولانا"] = ("solana", "سولانا", "Solana"),
        ["xrp"] = ("ripple", "ريبل", "XRP"), ["ripple"] = ("ripple", "ريبل", "XRP"), ["ريبل"] = ("ripple", "ريبل", "XRP"),
        ["bnb"] = ("binancecoin", "بي إن بي", "BNB"), ["doge"] = ("dogecoin", "دوجكوين", "Dogecoin"), ["dogecoin"] = ("dogecoin", "دوجكوين", "Dogecoin"),
    };

    private static readonly string[] GoldWords = ["ذهب", "الذهب", "gold", "xau"];

    // WMO weather codes, grouped (Open-Meteo): Arabic and English.
    private static (string Ar, string En) Sky(int code) => code switch
    {
        0 => ("صحو", "clear"),
        1 or 2 => ("غائم جزئياً", "partly cloudy"),
        3 => ("غائم", "overcast"),
        45 or 48 => ("ضباب", "foggy"),
        >= 51 and <= 57 => ("رذاذ", "drizzle"),
        >= 61 and <= 67 => ("مطر", "rain"),
        >= 71 and <= 77 => ("ثلج", "snow"),
        >= 80 and <= 82 => ("زخات مطر", "rain showers"),
        85 or 86 => ("زخات ثلج", "snow showers"),
        >= 95 => ("عاصفة رعدية", "thunderstorm"),
        _ => ("متقلب", "mixed"),
    };

    // ------------------------------------------------------------------ weather

    /// <summary>Weather for a place (the owner's default city when none is given). day: today, tomorrow or week.</summary>
    public async Task<string> WeatherAsync(string? place, string? day, bool arabic, CancellationToken cancellationToken)
    {
        var city = string.IsNullOrWhiteSpace(place) ? defaultCity() : place;
        if (string.IsNullOrWhiteSpace(city))
        {
            throw new LiveInfoException(
                "أي مدينة؟ قول لي مثلاً: «طقس طرابلس»، أو «خلي مدينتي طرابلس» وأحفظها.",
                "Which city? Say for example \"weather in Dubai\", or \"set my city to Tripoli\" and I will remember it.");
        }

        var (name, lat, lon) = await GeocodeAsync(city.Trim(), arabic, cancellationToken).ConfigureAwait(false);
        var url = "https://api.open-meteo.com/v1/forecast?latitude=" + lat.ToString("0.####", CultureInfo.InvariantCulture)
            + "&longitude=" + lon.ToString("0.####", CultureInfo.InvariantCulture)
            + "&current=temperature_2m,apparent_temperature,relative_humidity_2m,wind_speed_10m,weather_code"
            + "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max&timezone=auto&forecast_days=7";
        return FormatWeather(await web.GetAsync(new Uri(url), cancellationToken).ConfigureAwait(false), name, day, arabic);
    }

    private async Task<(string Name, double Lat, double Lon)> GeocodeAsync(string city, bool arabic, CancellationToken cancellationToken)
    {
        var key = FoldName(city);
        var query = Cities.TryGetValue(key, out var known)
            ? $"name={Uri.EscapeDataString(known.Name)}&countryCode={known.Country}"
            : "name=" + Uri.EscapeDataString(city);
        var json = await web.GetAsync(new Uri($"https://geocoding-api.open-meteo.com/v1/search?{query}&count=1&language={(arabic ? "ar" : "en")}"), cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array && results.GetArrayLength() > 0)
            {
                var first = results[0];
                var name = WebText.Clean(first.TryGetProperty("name", out var n) ? n.GetString() : city, 60);
                return (name.Length == 0 ? city : name, first.GetProperty("latitude").GetDouble(), first.GetProperty("longitude").GetDouble());
            }
        }
        catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new LiveInfoException("رد الموقع مش مفهوم.", "The location answer was not understood.");
        }

        throw new LiveInfoException($"ما لقيتش مدينة اسمها «{WebText.Clean(city, 40)}».", $"I could not find a place called \"{WebText.Clean(city, 40)}\".");
    }

    internal static string FormatWeather(string json, string name, string? day, bool arabic)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var daily = root.GetProperty("daily");
            var days = daily.GetProperty("time").GetArrayLength();
            string Line(int i)
            {
                var (ar, en) = Sky(daily.GetProperty("weather_code")[i].GetInt32());
                var hi = daily.GetProperty("temperature_2m_max")[i].GetDouble();
                var lo = daily.GetProperty("temperature_2m_min")[i].GetDouble();
                var rain = daily.TryGetProperty("precipitation_probability_max", out var p) && p[i].ValueKind == JsonValueKind.Number ? p[i].GetInt32() : (int?)null;
                var date = DateOnly.Parse(daily.GetProperty("time")[i].GetString()!, CultureInfo.InvariantCulture);
                var label = date.ToString("ddd d/M", CultureInfo.GetCultureInfo(arabic ? "ar-LY" : "en-US"));
                return arabic
                    ? $"{label}: {ar}، {Math.Round(lo)}–{Math.Round(hi)}°" + (rain is { } r ? $"، احتمال مطر {r}%" : string.Empty)
                    : $"{label}: {en}, {Math.Round(lo)}–{Math.Round(hi)}°C" + (rain is { } r2 ? $", {r2}% chance of rain" : string.Empty);
            }

            if (day is "week" or "الاسبوع")
            {
                return (arabic ? $"طقس {name} لأيام الأسبوع:\n" : $"Weather in {name} this week:\n") + string.Join('\n', Enumerable.Range(0, Math.Min(days, 7)).Select(Line));
            }

            if (day is "tomorrow" or "غدا" or "بكرة")
            {
                return (arabic ? $"طقس {name} غداً — " : $"Weather in {name} tomorrow — ") + Line(Math.Min(1, days - 1));
            }

            var current = root.GetProperty("current");
            var (skyAr, skyEn) = Sky(current.GetProperty("weather_code").GetInt32());
            var temp = Math.Round(current.GetProperty("temperature_2m").GetDouble());
            var feels = Math.Round(current.GetProperty("apparent_temperature").GetDouble());
            var humidity = current.GetProperty("relative_humidity_2m").GetDouble();
            var wind = Math.Round(current.GetProperty("wind_speed_10m").GetDouble());
            return arabic
                ? $"الطقس في {name} الحين: {skyAr}، {temp}° (الإحساس {feels}°)، رطوبة {humidity:0}%، رياح {wind} كم/س.\nاليوم — {Line(0)}"
                : $"Weather in {name} now: {skyEn}, {temp}°C (feels like {feels}°), humidity {humidity:0}%, wind {wind} km/h.\nToday — {Line(0)}";
        }
        catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException)
        {
            throw new LiveInfoException("رد الطقس مش مفهوم.", "The weather answer was not understood.");
        }
    }

    // ------------------------------------------------------------------ prices

    /// <summary>The price of a currency, a crypto coin or gold. <paramref name="inCurrency"/> is for currencies (default LYD, or USD for the dinar).</summary>
    public async Task<string> PriceAsync(string asset, string? inCurrency, bool arabic, CancellationToken cancellationToken)
    {
        var key = FoldName(asset);
        if (GoldWords.Contains(key, StringComparer.Ordinal) || key is "gold price")
        {
            return FormatCrypto(await CoinsAsync("pax-gold", cancellationToken).ConfigureAwait(false), "pax-gold", arabic ? "الذهب" : "Gold", arabic, gold: true);
        }

        if (Coins.TryGetValue(key, out var coin))
        {
            return FormatCrypto(await CoinsAsync(coin.Id, cancellationToken).ConfigureAwait(false), coin.Id, arabic ? coin.Ar : coin.En, arabic, gold: false);
        }

        var from = FiatCode(key) ?? throw new LiveInfoException($"ما عرفتش «{WebText.Clean(asset, 30)}». جرب دولار، يورو، بيتكوين أو ذهب.", $"I don't know \"{WebText.Clean(asset, 30)}\". Try dollar, euro, bitcoin or gold.");
        var to = inCurrency is { Length: > 0 } ? FiatCode(FoldName(inCurrency)) ?? throw new LiveInfoException("عملة التحويل مش معروفة.", "The target currency is not known.") : from == "LYD" ? "USD" : "LYD";
        var json = await web.GetAsync(new Uri("https://open.er-api.com/v6/latest/" + from), cancellationToken).ConfigureAwait(false);
        return FormatRate(json, from, to, arabic);
    }

    private static string? FiatCode(string key) =>
        Fiat.TryGetValue(key, out var code) ? code : key.Length == 3 && key.All(c => c is >= 'a' and <= 'z') ? key.ToUpperInvariant() : null;

    private Task<string> CoinsAsync(string id, CancellationToken cancellationToken) =>
        web.GetAsync(new Uri("https://api.coingecko.com/api/v3/simple/price?vs_currencies=usd&include_24hr_change=true&ids=" + id), cancellationToken);

    internal static string FormatRate(string json, string from, string to, bool arabic)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.GetProperty("result").GetString() != "success" || !root.GetProperty("rates").TryGetProperty(to, out var rate))
            {
                throw new LiveInfoException("ما لقيتش سعر لهذه العملة.", "No rate was found for that currency.");
            }

            var value = rate.GetDouble();
            var updated = root.TryGetProperty("time_last_update_utc", out var u) ? WebText.Clean(u.GetString(), 40) : string.Empty;
            var shown = value >= 100 ? value.ToString("0.#", CultureInfo.InvariantCulture) : value.ToString("0.####", CultureInfo.InvariantCulture);
            return arabic
                ? $"1 {from} = {shown} {to} (السعر العالمي المتوسط، مش سعر السوق الموازي)." + (updated.Length > 0 ? $"\nآخر تحديث: {updated}" : string.Empty)
                : $"1 {from} = {shown} {to} (mid-market rate, not a local parallel-market rate)." + (updated.Length > 0 ? $"\nUpdated: {updated}" : string.Empty);
        }
        catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new LiveInfoException("رد الأسعار مش مفهوم.", "The rates answer was not understood.");
        }
    }

    internal static string FormatCrypto(string json, string id, string label, bool arabic, bool gold)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var entry = document.RootElement.GetProperty(id);
            var usd = entry.GetProperty("usd").GetDouble();
            var change = entry.TryGetProperty("usd_24h_change", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : (double?)null;
            var price = usd.ToString(usd >= 100 ? "#,0.##" : "0.####", CultureInfo.InvariantCulture);
            var moved = change is { } pct ? (arabic ? $" ({pct:+0.0;-0.0}% خلال 24 ساعة)" : $" ({pct:+0.0;-0.0}% in 24h)") : string.Empty;
            if (gold)
            {
                var gram = (usd / OunceGrams).ToString("0.##", CultureInfo.InvariantCulture);
                return arabic
                    ? $"{label}: الأوقية {price} دولار والجرام حوالي {gram} دولار{moved}. (سعر عالمي تقريبي من توكن PAXG، مش سعر السوق المحلي)"
                    : $"{label}: {price} USD per ounce, about {gram} USD per gram{moved}. (Approximate world price from the PAXG token, not a local market price.)";
            }

            return arabic ? $"{label}: {price} دولار{moved}." : $"{label}: {price} USD{moved}.";
        }
        catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new LiveInfoException("رد الأسعار مش مفهوم.", "The price answer was not understood.");
        }
    }

    // ------------------------------------------------------------------ news

    public async Task<string> NewsAsync(string? source, int count, bool arabic, CancellationToken cancellationToken)
    {
        var feed = Feeds.FirstOrDefault(f => f.Id == source) ?? Feeds[arabic ? 0 : 1];
        var xml = await web.GetAsync(new Uri(feed.Url), cancellationToken).ConfigureAwait(false);
        var items = ParseFeed(xml, Math.Clamp(count, 1, MaxHeadlines));
        if (items.Count == 0)
        {
            throw new LiveInfoException("ما لقيتش أخبار الحين.", "I found no headlines right now.");
        }

        return (arabic ? $"آخر الأخبار ({feed.Name}):\n" : $"Latest headlines ({feed.Name}):\n") + string.Join('\n', items.Select((t, i) => $"{i + 1}. {t}"));
    }

    internal static IReadOnlyList<string> ParseFeed(string xml, int max)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0 });
            var document = XDocument.Load(reader);
            return [.. document.Descendants("item")
                .Select(i => WebText.Clean((string?)i.Element("title"), 160))
                .Where(t => t.Length > 0)
                .Take(max)];
        }
        catch (XmlException)
        {
            throw new LiveInfoException("رد الأخبار مش مفهوم.", "The news answer was not understood.");
        }
    }

    // ------------------------------------------------------------------ search

    public async Task<string> SearchAsync(string query, bool arabic, CancellationToken cancellationToken)
    {
        var answer = await search.SearchAsync(query, 5, cancellationToken).ConfigureAwait(false);
        if (answer.Hits.Count == 0 && answer.Summary is null)
        {
            throw new LiveInfoException("ما لقيتش نتائج لهذا البحث.", "The search found no results.");
        }

        var text = new System.Text.StringBuilder();
        if (answer.Summary is not null)
        {
            text.AppendLine(answer.Summary);
        }

        for (var i = 0; i < answer.Hits.Count; i++)
        {
            var hit = answer.Hits[i];
            text.Append($"{i + 1}. {hit.Title}");
            if (hit.Domain.Length > 0)
            {
                text.Append($" ({hit.Domain})");
            }

            text.AppendLine(hit.Snippet.Length > 0 ? " — " + hit.Snippet : string.Empty);
        }

        return (arabic ? "نتائج البحث:\n" : "Search results:\n") + text.ToString().TrimEnd();
    }

    // Lower case, one form of alef/ya/ta marbuta, no diacritics, no leading article: the table keys.
    internal static string FoldName(string text)
    {
        var chars = text.Trim().ToLowerInvariant().Where(c => !(c is >= 'ً' and <= 'ٟ' or 'ـ')).Select(c => c switch { 'أ' or 'إ' or 'آ' => 'ا', 'ى' => 'ي', 'ة' => 'ه', _ => c });
        var plain = string.Join(' ', new string([.. chars]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return plain.StartsWith("ال", StringComparison.Ordinal) && plain.Length > 4 && !Cities.ContainsKey(plain) && !Fiat.ContainsKey(plain) && !Coins.ContainsKey(plain) && !GoldWords.Contains(plain, StringComparer.Ordinal) ? plain[2..] : plain;
    }
}
