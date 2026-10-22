using System.Text.Json;
using Omi.Brain;

namespace Omi.Brain.Tests;

/// <summary>The owner's proactivity controls are routed locally, and before scheduling. Router only: nothing is executed.</summary>
public class ProactiveRoutingTests
{
    private static (string Tool, JsonElement Args)? Route(string utterance)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);
        if (intent is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(intent.ArgumentsJson);
        return (intent.Tool, document.RootElement.Clone());
    }

    private static string Action(string utterance)
    {
        var (tool, args) = Route(utterance)!.Value;
        Assert.Equal(ProactiveTools.Settings, tool);
        return args.GetProperty("action").GetString()!;
    }

    [Theory]
    [InlineData("وقف ملخص الصباح", "brief_off")]
    [InlineData("طفي الملخص اليومي", "brief_off")]
    [InlineData("turn off the morning brief", "brief_off")]
    [InlineData("شغل ملخص الصباح", "brief_on")]
    [InlineData("enable the daily briefing", "brief_on")]
    [InlineData("ملخص الصباح", "brief_now")]
    [InlineData("عطيني ملخص الصباح", "brief_now")]
    [InlineData("show me the morning brief", "brief_now")]
    [InlineData("شن إعدادات المبادرة؟", "status")]
    [InlineData("شن وقت ملخص الصباح", "status")]
    [InlineData("proactive settings", "status")]
    [InlineData("وقف التنبيه قبل المواعيد", "heads_up_off")]
    [InlineData("turn off the heads-up", "heads_up_off")]
    [InlineData("نبهني قبل المواعيد", "heads_up_on")]
    [InlineData("remind me before my appointments", "heads_up_on")]
    public void Each_control_reaches_the_proactive_tool(string utterance, string action) =>
        Assert.Equal(action, Action(utterance));

    [Theory]
    [InlineData("خلي ملخص الصباح الساعة 7", 7 * 60)]
    [InlineData("ملخص الصباح الساعة ٧:٣٠", 7 * 60 + 30)]
    [InlineData("غير وقت ملخص الصباح الى الساعة 9 الصبح", 9 * 60)]
    [InlineData("set the morning brief to 6:45 am", 6 * 60 + 45)]
    [InlineData("morning brief at 7 pm", 19 * 60)]
    public void The_brief_time_is_read_as_minutes_after_midnight(string utterance, int minutes)
    {
        var (_, args) = Route(utterance)!.Value;
        Assert.Equal("brief_time", args.GetProperty("action").GetString());
        Assert.Equal(minutes, args.GetProperty("minutes").GetInt32());
    }

    [Theory]
    [InlineData("نبهني قبل المواعيد بـ 30 دقيقة", 30)]
    [InlineData("ذكرني قبل كل موعد ب10 دقايق", 10)]
    [InlineData("نبهني 20 دقيقة قبل مواعيدي", 20)]
    [InlineData("remind me 30 minutes before appointments", 30)]
    [InlineData("set the heads-up to 45 minutes", 45)]
    public void The_heads_up_lead_is_a_setting_not_a_reminder(string utterance, int minutes)
    {
        var (tool, args) = Route(utterance)!.Value;
        Assert.Equal(ProactiveTools.Settings, tool);
        Assert.Equal("heads_up_minutes", args.GetProperty("action").GetString());
        Assert.Equal(minutes, args.GetProperty("minutes").GetInt32());
    }

    [Fact]
    public void A_change_remembers_the_language_it_was_asked_in_and_a_read_does_not()
    {
        Assert.Equal("ar", Route("وقف ملخص الصباح")!.Value.Args.GetProperty("lang").GetString());
        Assert.Equal("en", Route("turn off the morning brief")!.Value.Args.GetProperty("lang").GetString());
        Assert.False(Route("ملخص الصباح")!.Value.Args.TryGetProperty("lang", out _));
    }

    [Theory]
    [InlineData("remind me 10 minutes before my meeting at 5 pm")]
    [InlineData("ذكرني بعد 10 دقايق اشرب ماء")]
    [InlineData("شن عندي مواعيد")]
    public void A_sentence_about_one_appointment_stays_a_scheduling_sentence(string utterance) =>
        Assert.NotEqual(ProactiveTools.Settings, Route(utterance)?.Tool);

    [Fact]
    public void The_agent_brief_is_still_the_agent_brief() =>
        Assert.Equal(AgentTools.Do, Route("brief me")!.Value.Tool);
}
