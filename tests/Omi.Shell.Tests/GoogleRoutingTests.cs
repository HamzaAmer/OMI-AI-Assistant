namespace Omi.Shell.Tests;

/// <summary>
/// Calendar and email requests through the real runtime: the local router (reminders, the brief, settings) must not swallow them, so
/// they reach the model with the Google tools; and the brief and heads-up settings keep their local commands.
/// </summary>
public class GoogleRoutingTests
{
    [Theory]
    [InlineData("شن عندي في التقويم بكرة؟")]
    [InlineData("شن الايميلات الجديدة؟")]
    [InlineData("ارسل ايميل لأحمد اني بنتأخر")]
    [InlineData("what is on my calendar tomorrow?")]
    [InlineData("check my unread emails")]
    public async Task A_calendar_or_email_request_reaches_the_model(string request)
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();

        await f.TelegramSays(request);

        Assert.Contains(request, f.Llm.UserTexts);
    }

    [Fact]
    public async Task The_proactive_settings_stay_local_commands()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(new DateTimeOffset(2026, 10, 16, 9, 0, 0, TimeSpan.Zero)));

        await f.TelegramSays("نبهني قبل المواعيد بـ 20 دقيقة");

        Assert.Contains("قبل 20 دقيقة", f.LastTelegramText);
        Assert.Empty(f.Llm.UserTexts);
    }
}
