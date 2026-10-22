using Omi.Scheduling;

namespace Omi.Shell.Tests;

/// <summary>
/// The morning brief and the heads-up before appointments through the real runtime pieces (Telegram transport, local router, durable
/// scheduler, personal agent) with a manual clock. The loop is ticked by hand, so nothing depends on timing.
/// </summary>
[Collection("LatencySensitive")]
public class ProactiveRuntimeTests
{
    [Fact]
    public async Task The_owner_sets_the_heads_up_by_telegram_and_gets_it_once_before_the_appointment()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        f.StartRuntime(scheduleTime: clock);

        await f.TelegramSays("نبهني قبل المواعيد بـ 30 دقيقة");
        Assert.Contains("قبل 30 دقيقة", f.LastTelegramText);
        Assert.Empty(f.Scheduler!.List(includeFinished: true));

        await f.TelegramSays("ذكرني بعد ساعة موعد الدكتور");
        clock.Advance(TimeSpan.FromMinutes(31));
        await f.Proactive!.TickAsync();
        await f.Proactive.TickAsync();

        var headsUp = Assert.Single(f.Api.Sent, m => m.Text.StartsWith("⏳", StringComparison.Ordinal));
        Assert.Contains("بعد 29 دقيقة (13:00)", headsUp.Text);
        Assert.Contains("الدكتور", headsUp.Text);
        Assert.Empty(f.Executed);
    }

    [Fact]
    public async Task The_morning_brief_is_sent_once_with_the_day_and_can_be_switched_off()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(new DateTimeOffset(2026, 10, 16, 7, 0, 0, TimeSpan.Zero));
        f.StartRuntime(scheduleTime: clock);
        await f.TelegramSays("ذكرني بعد 3 ساعات اتصل بالبنك");

        clock.Advance(TimeSpan.FromHours(1));
        await f.Proactive!.TickAsync();
        await f.Proactive.TickAsync();

        var brief = Assert.Single(f.Api.Sent, m => m.Text.StartsWith("☀️", StringComparison.Ordinal));
        Assert.Contains("10:00 اتصل بالبنك", brief.Text);

        await f.TelegramSays("وقف ملخص الصباح");
        Assert.Contains("ملخص الصباح: موقوف", f.LastTelegramText);
        clock.Advance(TimeSpan.FromDays(1));
        await f.Proactive.TickAsync();
        Assert.Single(f.Api.Sent, m => m.Text.StartsWith("☀️", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_brief_can_be_asked_for_and_says_so_when_the_day_is_empty()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(new DateTimeOffset(2026, 10, 16, 9, 0, 0, TimeSpan.Zero)));

        await f.TelegramSays("ملخص الصباح");
        Assert.Contains("ما عندك مواعيد اليوم", f.LastTelegramText);

        await f.TelegramSays("ذكرني بعد ساعتين اجتماع الفريق");
        await f.TelegramSays("ملخص الصباح");
        Assert.Contains("11:00 اجتماع الفريق", f.LastTelegramText);
        Assert.DoesNotContain("from model", f.LastTelegramText);
    }

    [Fact]
    public async Task A_brief_that_reached_no_channel_is_tried_again_on_the_next_tick()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(new DateTimeOffset(2026, 10, 16, 7, 0, 0, TimeSpan.Zero));
        f.StartRuntime(scheduleTime: clock);
        await f.TelegramSays("ذكرني بعد 3 ساعات اتصل بالبنك");
        var proactivity = new Proactivity(f.Scheduler!);
        clock.Advance(TimeSpan.FromHours(1));

        var silent = new Omi.Runtime.ProactiveService(proactivity, null, [new Omi.Runtime.RuntimeNoticeChannel()], clock);
        Assert.Equal(0, await silent.TickAsync());
        Assert.NotNull(proactivity.BriefDue(clock.GetUtcNow()));

        Assert.Equal(1, await f.Proactive!.TickAsync());
        Assert.Null(proactivity.BriefDue(clock.GetUtcNow()));
    }
}
