using Jarvis.Brain;
using Jarvis.Scheduling;

namespace Jarvis.Shell.Tests;

/// <summary>
/// The local-first invariant through the real runtime pieces: a known command never waits for (or fails with) a text provider, on
/// Telegram, on the Desktop and when scheduled. The "display" is a fake tool; nothing touches the machine.
/// </summary>
[Collection("LatencySensitive")]
public class LocalFirstParityTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    private static void AddFakeBrightness(RuntimeFixture f) =>
        f.Registry.Register([new ToolDefinition(
            "set_brightness",
            "Fake display brightness.",
            [new ToolParameter("percent", "0-100.", ToolParameterKind.Integer, false, Min: 0, Max: 100),
                new ToolParameter("change", "-100..100.", ToolParameterKind.Integer, false, Min: -100, Max: 100)],
            ToolSafety.LowRiskAction,
            (args, _) =>
            {
                lock (f.Executed)
                {
                    f.Executed.Add(args.GetInt("change") is { } change ? $"brightness:change:{change}" : $"brightness:set:{args.GetInt("percent")}");
                }

                return Task.FromResult(ToolResult.Ok(new { status = "success", state = "Brightness 55%" }));
            },
            _ => "Change brightness")]);

    // Fakes only: nothing is captured and nothing is powered off. The power tool is reversible-class, so the real approval gate asks.
    private static void AddFakeScreenshotAndPower(RuntimeFixture f) =>
        f.Registry.Register(
        [
            new ToolDefinition(
                "take_screenshot", "Fake screenshot.", [new ToolParameter("target", "t", ToolParameterKind.String, false, 64)],
                ToolSafety.LowRiskAction,
                (_, _) =>
                {
                    lock (f.Executed) { f.Executed.Add("screenshot"); }
                    return Task.FromResult(ToolResult.Ok(new { status = "success", delivered = true }));
                },
                _ => "Take a screenshot of the screen"),
            new ToolDefinition(
                "power_action", "Fake power.", [new ToolParameter("action", "a", ToolParameterKind.String, true, 10)],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    lock (f.Executed) { f.Executed.Add("power:" + args.GetString("action")); }
                    return Task.FromResult(ToolResult.Ok(new { status = "success" }));
                },
                args => "Power: " + args.GetString("action")),
        ]);

    [Fact]
    public async Task Screenshot_routes_locally_on_telegram_and_desktop_with_every_provider_down()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(fail: _ => true);
        AddFakeScreenshotAndPower(f);

        await f.TelegramSays("خذ سكرين شوت");
        var telegram = f.LastTelegramText;
        var (core, _) = await f.OpenDesktopAsync();
        var command = core.Submit("take a screenshot");
        await ShellRig.Until(() => command.IsFinished);

        Assert.Equal(["screenshot", "screenshot"], f.Executed);
        Assert.Empty(f.Llm.UserTexts);
        Assert.Contains("لقطة", telegram);
        Assert.Contains("screenshot", command.Reply, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Power_commands_route_locally_but_still_wait_for_approval_and_a_denial_runs_nothing()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(fail: _ => true);
        AddFakeScreenshotAndPower(f);
        var asked = new List<string>();
        var approve = false;
        f.Authority!.Raised += raised =>
        {
            lock (asked) { asked.Add(raised.Summary); }
            f.Authority.Decide(raised.Id, approve);
        };

        await f.TelegramSays("طفي الكمبيوتر");
        await f.TelegramSays("restart the computer");

        Assert.Equal(["Power: shutdown", "Power: restart"], asked);
        Assert.Empty(f.Executed);
        Assert.Empty(f.Llm.UserTexts);

        approve = true;
        await f.TelegramSays("حط الكمبيوتر سليب");

        Assert.Equal(["power:sleep"], f.Executed);
        Assert.Empty(f.Llm.UserTexts);
    }

    [Fact]
    public async Task A_vague_power_phrase_never_becomes_a_power_action()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();
        AddFakeScreenshotAndPower(f);

        await f.TelegramSays("طفيها");
        await f.TelegramSays("اقفل");

        Assert.Empty(f.Executed);
    }

    [Fact]
    public async Task A_scheduled_power_command_uses_the_same_route_and_the_same_approval()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(Start);
        f.StartRuntime(scheduleTime: clock, fail: _ => true);
        AddFakeScreenshotAndPower(f);
        var asked = new List<string>();
        var approve = true;
        f.Authority!.Raised += raised =>
        {
            lock (asked) { asked.Add(raised.Summary); }
            f.Authority.Decide(raised.Id, approve);
        };

        // Creating a schedule that runs a power action asks once (approved here); each due occurrence asks again (denied here).
        await f.TelegramSays("طفي الكمبيوتر بعد 10 دقايق");
        approve = false;
        var task = f.Scheduler!.Find(1);
        Assert.NotNull(task);
        var askedAtCreation = asked.Count;

        clock.Advance(TimeSpan.FromMinutes(10));
        await f.Scheduler.ScanAsync();
        await f.Scheduler.WhenIdleAsync();

        Assert.True(asked.Count > askedAtCreation, "the due occurrence asks the owner again");
        Assert.StartsWith("Schedule a command", asked[0], StringComparison.Ordinal);
        Assert.All(asked.Skip(askedAtCreation), a => Assert.Equal("Power: shutdown", a));
        Assert.Empty(f.Executed);
        Assert.Empty(f.Llm.UserTexts);
    }

    [Fact]
    public async Task The_owners_brightness_command_runs_locally_on_telegram_and_desktop_with_every_provider_down()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(fail: _ => true);
        AddFakeBrightness(f);

        await f.TelegramSays("نقص ضي الشاشة 15%");
        var telegramReply = f.LastTelegramText;

        var (core, _) = await f.OpenDesktopAsync();
        var command = core.Submit("نقص ضي الشاشة 15%");
        await ShellRig.Until(() => command.IsFinished);

        Assert.Equal(["brightness:change:-15", "brightness:change:-15"], f.Executed);
        Assert.Empty(f.Llm.UserTexts);
        Assert.Contains("55%", telegramReply);
        Assert.Equal(telegramReply, command.Reply);
        Assert.DoesNotContain("rejected", telegramReply, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Absolute_and_malformed_percentages_behave_the_same_on_both_surfaces()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(fail: _ => true);
        AddFakeBrightness(f);
        var (core, _) = await f.OpenDesktopAsync();

        await f.TelegramSays("خلي السطوع 50%");
        await f.TelegramSays("نقص السطوع 150%");
        var bad = f.LastTelegramText;
        var desktop = core.Submit("نقص السطوع 150%");
        await ShellRig.Until(() => desktop.IsFinished);

        Assert.Equal(["brightness:set:50"], f.Executed);
        Assert.Equal(bad, desktop.Reply);
        Assert.Contains("100", bad);
        Assert.Empty(f.Llm.UserTexts);
    }

    [Fact]
    public async Task A_model_required_request_gets_the_neutral_sentence_when_providers_fail_and_the_answer_when_they_do_not()
    {
        await using var down = RuntimeFixture.Create();
        down.StartRuntime(fail: _ => true);
        await down.TelegramSays("اشرح لي الفرق بين RAM و ROM");
        var (core, _) = await down.OpenDesktopAsync();
        var desktop = core.Submit("اشرح لي الفرق بين RAM و ROM");
        await ShellRig.Until(() => desktop.IsFinished);

        Assert.Contains(BrainService.ModelUnavailableArabic, down.LastTelegramText);
        Assert.Contains(BrainService.ModelUnavailableArabic, desktop.Reply);
        Assert.DoesNotContain("provider down", down.LastTelegramText!);
        Assert.Equal(2, down.Llm.UserTexts.Count);

        await using var up = RuntimeFixture.Create();
        up.StartRuntime();
        await up.TelegramSays("اشرح لي الفرق بين RAM و ROM");
        Assert.Contains("from model", up.LastTelegramText);
    }

    [Fact]
    public async Task A_scheduled_brightness_command_uses_the_same_local_route_with_no_model()
    {
        await using var f = RuntimeFixture.Create();
        var clock = new TestClock(Start);
        f.StartRuntime(scheduleTime: clock, fail: _ => true);
        AddFakeBrightness(f);
        // Creating a schedule that runs a command asks the owner once; the owner approves it here.
        f.Authority!.Raised += raised => f.Authority.Decide(raised.Id, true);

        await f.TelegramSays("نقص ضي الشاشة 15% بعد 10 دقايق");
        var task = f.Scheduler!.Find(1)!;
        Assert.Equal(ScheduleAction.Command, task.Action);
        Assert.Empty(f.Executed);

        clock.Advance(TimeSpan.FromMinutes(10));
        await f.Scheduler.ScanAsync();
        await f.Scheduler.WhenIdleAsync();

        Assert.Equal(["brightness:change:-15"], f.Executed);
        Assert.Equal(OccurrenceStatus.Succeeded, f.Scheduler.History(task.Id, 1)[0].Status);
        Assert.Empty(f.Llm.UserTexts);
    }

    [Fact]
    public async Task Personal_agent_reads_and_scheduler_commands_need_no_provider()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(scheduleTime: new TestClock(Start), fail: _ => true);

        await f.TelegramSays("ضيف مشروع JARVIS");
        await f.TelegramSays("خلي JARVIS هو المشروع الحالي");
        await f.TelegramSays("شن نشتغل عليه؟");
        Assert.Contains("JARVIS", f.LastTelegramText);
        await f.TelegramSays("brief me");
        await f.TelegramSays("اعرض مهامي");

        Assert.Empty(f.Llm.UserTexts);
    }
}
