using System.Text.Json;
using Omi.Brain;

namespace Omi.Brain.Tests;

/// <summary>Deterministic local routing for brightness (the live owner bug) and the audited aliases. Router only: nothing is executed.</summary>
public class LocalRoutingFixTests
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

    [Theory]
    [InlineData("نقص ضي الشاشة 15%", -15)]
    [InlineData("نقص ضوء الشاشة 15%", -15)]
    [InlineData("نقص سطوع الشاشة 15%", -15)]
    [InlineData("نقص السطوع 15%", -15)]
    [InlineData("قلل السطوع 15%", -15)]
    [InlineData("وطي ضي الشاشة 15%", -15)]
    [InlineData("زيد ضي الشاشة 10%", 10)]
    [InlineData("زيد السطوع 10%", 10)]
    [InlineData("ارفع السطوع 10%", 10)]
    [InlineData("decrease brightness by 15%", -15)]
    [InlineData("reduce brightness by 15%", -15)]
    [InlineData("increase brightness by 10%", 10)]
    [InlineData("نقص ضي الشاشة 15 %", -15)]
    [InlineData("نقص ضي الشاشة ١٥٪", -15)]
    public void Relative_brightness_changes_are_percentage_points_through_the_existing_tool(string utterance, int change)
    {
        var (tool, args) = Route(utterance)!.Value;

        Assert.Equal("set_brightness", tool);
        Assert.Equal(change, args.GetProperty("change").GetInt32());
        Assert.False(args.TryGetProperty("percent", out _));
    }

    [Theory]
    [InlineData("خلي السطوع 50%", 50)]
    [InlineData("خلي ضي الشاشة 50%", 50)]
    [InlineData("السطوع 50%", 50)]
    [InlineData("set brightness to 50%", 50)]
    [InlineData("brightness 50%", 50)]
    public void Absolute_brightness_sets_a_percent(string utterance, int percent)
    {
        var (tool, args) = Route(utterance)!.Value;

        Assert.Equal("set_brightness", tool);
        Assert.Equal(percent, args.GetProperty("percent").GetInt32());
    }

    [Theory]
    [InlineData("نقص السطوع 150%")]
    [InlineData("زيد ضي الشاشة 0%")]
    [InlineData("خلي السطوع 200%")]
    public void A_percentage_that_is_not_one_is_refused_locally_and_nothing_is_changed(string utterance)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);

        Assert.NotNull(intent);
        Assert.NotNull(intent!.DirectAnswer);
        Assert.NotEqual("set_brightness", intent.Tool);
    }

    [Theory]
    [InlineData("شن مستوى السطوع", "get_system_controls")]
    [InlineData("شن ضي الشاشة", "get_system_controls")]
    [InlineData("شن نسبة الصوت", "get_system_controls")]
    [InlineData("شن الواي فاي", "get_system_controls")]
    [InlineData("my ip", "network_status")]
    [InlineData("هل في انترنت", "network_status")]
    [InlineData("الاغنية اللي بعدها", "media_control")]
    [InlineData("اللي قبلها", "media_control")]
    [InlineData("شن نسبة البطارية؟", "get_system_controls")]
    [InlineData("شن عنوان الاي بي متاعي", "network_status")]
    [InlineData("اعرض اجهزة الصوت", "audio_devices")]
    [InlineData("list displays", "display_status")]
    [InlineData("افتح Calculator", "open_application")]
    [InlineData("وطي الصوت 20%", "set_volume")]
    public void Common_forms_of_existing_commands_route_locally(string utterance, string tool)
    {
        Assert.Equal(tool, Route(utterance)?.Tool);
    }

    [Theory]
    [InlineData("اشرح لي الفرق بين RAM و ROM")]
    [InlineData("what is the capital of France")]
    [InlineData("اكتبلي رسالة اعتذار طويلة")]
    public void Knowledge_and_reasoning_requests_stay_with_the_model(string utterance)
    {
        Assert.Null(Route(utterance));
    }

    [Theory]
    [InlineData("خذ سكرين شوت")]
    [InlineData("خذ screenshot")]
    [InlineData("صور الشاشة")]
    [InlineData("صورلي الشاشة")]
    [InlineData("خذ صورة للشاشة")]
    [InlineData("ابعتلي سكرين شوت")]
    [InlineData("ابعتلي صورة الشاشة")]
    [InlineData("take a screenshot")]
    [InlineData("capture the screen")]
    [InlineData("send me a screenshot")]
    [InlineData("screenshot my screen")]
    public void Screenshot_requests_route_to_the_existing_screenshot_tool(string utterance)
    {
        var (tool, args) = Route(utterance)!.Value;

        Assert.Equal("take_screenshot", tool);
        Assert.Equal(JsonValueKind.Object, args.ValueKind);
    }

    [Theory]
    [InlineData("طفي الكمبيوتر", "shutdown")]
    [InlineData("اطفي الجهاز", "shutdown")]
    [InlineData("shut down the computer", "shutdown")]
    [InlineData("أعد تشغيل الكمبيوتر", "restart")]
    [InlineData("ريستارت الكمبيوتر", "restart")]
    [InlineData("restart the computer", "restart")]
    [InlineData("حط الكمبيوتر سليب", "sleep")]
    [InlineData("خلي الجهاز ينام", "sleep")]
    [InlineData("put the computer to sleep", "sleep")]
    [InlineData("اقفل الكمبيوتر", "lock")]
    [InlineData("lock the computer", "lock")]
    public void Explicit_power_requests_route_to_the_existing_power_tool(string utterance, string action)
    {
        var (tool, args) = Route(utterance)!.Value;

        Assert.Equal("power_action", tool);
        Assert.Equal(action, args.GetProperty("action").GetString());
    }

    [Theory]
    [InlineData("طفيها")]
    [InlineData("اقفل")]
    [InlineData("نام")]
    [InlineData("اطفي الشاشة")]
    [InlineData("shut down")]
    [InlineData("restart")]
    [InlineData("خذ سكرين شوت لـ Chrome")]
    public void Vague_or_targetless_phrases_are_neither_power_nor_screenshot(string utterance)
    {
        var route = Route(utterance);

        Assert.True(route is null || route.Value.Tool is not ("power_action" or "take_screenshot"), utterance);
    }

    [Theory]
    [InlineData("من أنا أكلم؟")]
    [InlineData("من أنت؟")]
    [InlineData("مين انت")]
    [InlineData("شن اسمك؟")]
    [InlineData("who are you?")]
    [InlineData("what is your name")]
    [InlineData("who am I talking to?")]
    public void Questions_about_the_assistant_are_answered_locally_with_the_one_product_identity(string utterance)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);

        Assert.NotNull(intent);
        Assert.True(intent!.DirectSucceeds);
        Assert.Contains("OMI", intent.DirectAnswer!);
        Assert.DoesNotContain("نيوترون", intent.DirectAnswer!);
        Assert.DoesNotContain("neutron", intent.DirectAnswer!, StringComparison.OrdinalIgnoreCase);
        var arabic = utterance.Any(c => c is >= '؀' and <= 'ۿ');
        Assert.Equal(arabic ? AssistantIdentity.IntroArabic : AssistantIdentity.IntroEnglish, intent.DirectAnswer);
    }

    [Theory]
    [InlineData("من أنا؟")]
    [InlineData("who am I?")]
    public void Who_am_i_is_about_the_owner_and_is_not_answered_with_the_assistant_identity(string utterance)
    {
        Assert.Null(new LocalIntentRouter().TryRoute(utterance)?.DirectAnswer);
    }

    [Fact]
    public void The_model_prompt_and_the_local_answer_share_one_identity_source()
    {
        Assert.StartsWith("You are OMI", BrainService.SystemPrompt);
        Assert.Contains(AssistantIdentity.PromptRule, BrainService.SystemPrompt);
        Assert.Equal("أنا OMI، مساعدك الشخصي.", AssistantIdentity.IntroArabic);
        Assert.Equal("I'm OMI, your personal assistant.", AssistantIdentity.IntroEnglish);
    }

    [Theory]
    [InlineData("ابعت رسالة واتساب لأحمد")]
    [InlineData("send an sms to Ahmed")]
    public void A_clearly_unsupported_operation_gets_a_local_answer_instead_of_a_model_call(string utterance)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);

        Assert.NotNull(intent?.DirectAnswer);
    }

    [Theory]
    [InlineData("send an email to Ahmed")]
    [InlineData("ارسل ايميل لأحمد")]
    [InlineData("ابعتلي ايميل لمدير المشروع")]
    public void Email_is_supported_now_so_it_is_not_answered_locally_as_unsupported(string utterance)
    {
        Assert.Null(new LocalIntentRouter().TryRoute(utterance)?.DirectAnswer);
    }
}
