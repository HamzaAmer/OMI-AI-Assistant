using System.Text.Json;
using Omi.Brain;

namespace Omi.Brain.Tests;

/// <summary>The clear live-information requests are routed locally, in Arabic and English. Router only: nothing is executed.</summary>
public class WebRoutingTests
{
    private static (string Tool, Dictionary<string, string> Args)? Route(string utterance)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);
        if (intent is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(intent.ArgumentsJson);
        return (intent.Tool, document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString()));
    }

    [Theory]
    [InlineData("شن الطقس في طرابلس", "طرابلس", "today", "ar")]
    [InlineData("شن الطقس في طرابلس؟", "طرابلس", "today", "ar")]
    [InlineData("طقس دبي بكره", "دبي", "tomorrow", "ar")]
    [InlineData("الطقس في بنغازي غدا", "بنغازي", "tomorrow", "ar")]
    [InlineData("weather in Dubai tomorrow", "dubai", "tomorrow", "en")]
    [InlineData("what's the weather in London", "london", "today", "en")]
    [InlineData("weather in Cairo this week", "cairo", "week", "en")]
    [InlineData("Tripoli weather", "tripoli", "today", "en")]
    public void Weather_with_a_city_reaches_the_weather_tool(string utterance, string place, string day, string lang)
    {
        var (tool, args) = Route(utterance)!.Value;
        Assert.Equal(WebToolNames.Weather, tool);
        Assert.Equal(place, args["place"]);
        Assert.Equal(day, args["day"]);
        Assert.Equal(lang, args["lang"]);
    }

    [Theory]
    [InlineData("شن الطقس اليوم", "ar")]
    [InlineData("كيف الطقس", "ar")]
    [InlineData("what's the weather", "en")]
    [InlineData("weather tomorrow", "en")]
    [InlineData("weather", "en")]
    public void Weather_without_a_city_uses_the_saved_one(string utterance, string lang)
    {
        var (tool, args) = Route(utterance)!.Value;
        Assert.Equal(WebToolNames.Weather, tool);
        Assert.False(args.ContainsKey("place"));
        Assert.Equal(lang, args["lang"]);
    }

    [Theory]
    [InlineData("سعر الدولار", "دولار")]
    [InlineData("شن سعر الدولار اليوم", "دولار")]
    [InlineData("بكم اليورو", "يورو")]
    [InlineData("سعر الذهب", "ذهب")]
    [InlineData("سعر البيتكوين", "بيتكوين")]
    [InlineData("bitcoin price", "bitcoin")]
    [InlineData("what is the price of gold", "gold")]
    [InlineData("how much is ethereum", "ethereum")]
    [InlineData("USD rate", "usd")]
    public void Prices_of_well_known_assets_reach_the_price_tool(string utterance, string asset)
    {
        var (tool, args) = Route(utterance)!.Value;
        Assert.Equal(WebToolNames.Price, tool);
        Assert.Equal(asset, args["asset"].StartsWith("ال", StringComparison.Ordinal) ? args["asset"][2..] : args["asset"]);
    }

    [Theory]
    [InlineData("اخبار اليوم", "ar")]
    [InlineData("شن اخر الاخبار", "ar")]
    [InlineData("what's the latest news", "en")]
    [InlineData("give me the headlines", "en")]
    public void News_reaches_the_news_tool(string utterance, string lang)
    {
        var (tool, args) = Route(utterance)!.Value;
        Assert.Equal(WebToolNames.News, tool);
        Assert.Equal(lang, args["lang"]);
    }

    [Theory]
    [InlineData("search the web for best laptops 2026", "best laptops 2026")]
    [InlineData("Search the web for Open-Meteo API", "Open-Meteo API")]
    [InlineData("ابحث في النت عن مطاعم في طرابلس", "مطاعم في طرابلس")]
    [InlineData("دور في الانترنت على اسعار اللابتوبات", "اسعار اللابتوبات")]
    [InlineData("look up cheap flights online", "cheap flights")]
    public void Web_search_sends_only_the_query_text(string utterance, string query)
    {
        var (tool, args) = Route(utterance)!.Value;
        Assert.Equal(WebToolNames.Search, tool);
        Assert.Equal(query, args["query"]);
        Assert.Equal(new[] { "lang", "query" }, args.Keys.Order().ToArray());
    }

    [Theory]
    [InlineData("خلي مدينتي طرابلس", "طرابلس")]
    [InlineData("set my city to Dubai", "dubai")]
    public void Setting_the_default_city_is_a_local_setting(string utterance, string city)
    {
        var (tool, args) = Route(utterance)!.Value;
        Assert.Equal(WebToolNames.SetCity, tool);
        Assert.Equal(city, args["place"]);
    }

    [Theory]
    [InlineData("اشرح لي كيف يتكون المطر")]
    [InlineData("what is the price of a house in the suburbs of a big city that has many people")]
    [InlineData("سعر الهاتف")]
    [InlineData("ذكرني بعد ساعة بالاخبار")]
    [InlineData("open the news website")]
    [InlineData("search for report.pdf")]
    [InlineData("افتح الكروم")]
    public void Anything_that_is_not_a_clear_live_info_request_is_left_to_the_other_rules_or_the_model(string utterance)
    {
        var routed = Route(utterance);
        Assert.True(routed is null || routed.Value.Tool is not (WebToolNames.Weather or WebToolNames.Price or WebToolNames.News or WebToolNames.Search or WebToolNames.SetCity), utterance);
    }

    [Fact]
    public void Existing_commands_are_not_taken_by_the_web_rules()
    {
        Assert.Equal("proactive_settings", Route("ملخص الصباح")!.Value.Tool);
        Assert.NotEqual(WebToolNames.News, Route("ذكرني بكرة الساعة 5 بالاخبار")?.Tool);
    }

    [Fact]
    public void The_web_family_is_chosen_for_live_info_requests_and_fits_the_budget()
    {
        Assert.Contains(ToolFamilies.Classify("what is the bitcoin price"), f => f.Id == "web");
        Assert.Contains(ToolFamilies.Classify("اخبار الرياضة"), f => f.Id == "web");
        Assert.DoesNotContain(ToolFamilies.Classify("افتح الكروم"), f => f.Id == "web");
        Assert.All(ToolFamilies.All.First(f => f.Id == "web").Tools, t => Assert.DoesNotContain(t, ToolFamilies.All.Where(f => f.Id != "web").SelectMany(f => f.Tools)));
    }
}
