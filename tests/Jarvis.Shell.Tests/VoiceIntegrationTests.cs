using Jarvis.Brain;
using Jarvis.Infrastructure.Voice;
using Jarvis.Runtime;
using Jarvis.Scheduling;
using Jarvis.Voice;

namespace Jarvis.Shell.Tests;

/// <summary>
/// Voice as another surface of the one Brain: the spoken transcript goes through the same local-first router, tools, policy and
/// approvals as typed text. Everything is fake (microphone, recognizer, synthesizer, speaker, display, power); nothing is recorded,
/// played or changed on the machine, and no cloud speech provider is called.
/// </summary>
[Collection("LatencySensitive")]
public class VoiceIntegrationTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(RuntimeFixture F, VoiceFakes Fakes)> StartAsync(Func<string, bool>? fail = null, TimeProvider? scheduleTime = null)
    {
        var f = RuntimeFixture.Create();
        var fakes = new VoiceFakes();
        VoiceSettingsStore.Save(f.Directory, new VoiceSettings { Mode = VoiceMode.Enabled, SpeakAcknowledgement = false });
        f.VoiceFactory = bridge => fakes.Build(f, bridge);
        Assert.NotNull(f.StartRuntime(fail: fail, polling: true, scheduleTime: scheduleTime));
        await ShellRig.Until(() => f.App!.Service.Health().Online);
        await ShellRig.Until(() => fakes.Runtime is { Controller.State: VoiceState.WakeListening }, 15);
        return (f, fakes);
    }

    // Push-to-talk, the reliable path: hold, speak (loud frames), release.
    private static async Task SpeakAsync(VoiceFakes fakes, string transcript)
    {
        fakes.Recognizer.Script.Enqueue(transcript);
        fakes.Runtime!.Command("ptt-start", null);
        await ShellRig.Until(() => fakes.Runtime.Controller.Snapshot.PushToTalk, 10);
        for (var i = 0; i < 30; i++)
        {
            fakes.Input.Push(VoicePcm.Frame(9000));
        }

        fakes.Runtime.Command("ptt-stop", null);
    }

    private static void AddFakes(RuntimeFixture f)
    {
        f.Registry.Register(
        [
            new ToolDefinition(
                "set_brightness", "Fake display brightness.",
                [new ToolParameter("percent", "0-100.", ToolParameterKind.Integer, false, Min: 0, Max: 100),
                    new ToolParameter("change", "-100..100.", ToolParameterKind.Integer, false, Min: -100, Max: 100)],
                ToolSafety.LowRiskAction,
                (args, _) =>
                {
                    lock (f.Executed) { f.Executed.Add("brightness:" + (args.GetInt("change") is { } c ? "change:" + c : "set:" + args.GetInt("percent"))); }
                    return Task.FromResult(ToolResult.Ok(new { status = "success", state = "Brightness 55%" }));
                },
                _ => "Change brightness"),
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
    }

    [Fact]
    public async Task A_spoken_brightness_command_runs_locally_with_zero_text_model_calls()
    {
        var (f, fakes) = await StartAsync(fail: _ => true);
        await using var _f = f;
        AddFakes(f);

        await SpeakAsync(fakes, "نقص ضي الشاشة 15%");

        await ShellRig.Until(() => f.Executed.Count == 1, 15);
        Assert.Equal(["brightness:change:-15"], f.Executed);
        Assert.Empty(f.Llm.UserTexts);
        await ShellRig.Until(() => !fakes.Synthesizer.Said.IsEmpty, 15);
        Assert.Contains("55%", fakes.Synthesizer.Said.First());
    }

    [Fact]
    public async Task A_spoken_question_that_needs_the_model_goes_through_the_shared_path_and_is_spoken()
    {
        var (f, fakes) = await StartAsync();
        await using var _f = f;

        await SpeakAsync(fakes, "اشرح لي الفرق بين RAM و ROM");

        await ShellRig.Until(() => !fakes.Synthesizer.Said.IsEmpty, 15);
        Assert.Contains("from model", fakes.Synthesizer.Said.First());
        Assert.Single(f.Llm.UserTexts);
    }

    [Fact]
    public async Task When_every_text_provider_fails_the_voice_says_the_neutral_sentence_never_provider_text()
    {
        var (f, fakes) = await StartAsync(fail: _ => true);
        await using var _f = f;

        await SpeakAsync(fakes, "اشرح لي الفرق بين RAM و ROM");

        await ShellRig.Until(() => !fakes.Synthesizer.Said.IsEmpty, 15);
        var said = fakes.Synthesizer.Said.First();
        Assert.DoesNotContain("provider down", said);
        Assert.DoesNotContain("Groq", said, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Personal_agent_and_the_scheduler_answer_a_spoken_request_like_text()
    {
        var (f, fakes) = await StartAsync(fail: _ => true, scheduleTime: new TestClock(Start));
        await using var _f = f;
        f.Agent!.Execute(new Jarvis.Intelligence.AgentCommand("project_create", "JARVIS"));
        f.Agent.Execute(new Jarvis.Intelligence.AgentCommand("focus_set", "JARVIS"));

        await SpeakAsync(fakes, "شن نشتغل عليه؟");
        await ShellRig.Until(() => !fakes.Synthesizer.Said.IsEmpty, 15);
        Assert.Contains("JARVIS", fakes.Synthesizer.Said.First());

        await ShellRig.Until(() => fakes.Runtime!.Controller.State is VoiceState.Listening or VoiceState.WakeListening, 15);
        await SpeakAsync(fakes, "ذكرني بعد 10 دقايق اشرب ماء");
        await ShellRig.Until(() => f.Scheduler!.Find(1) is not null, 15);
        Assert.Equal(ScheduleAction.Reminder, f.Scheduler!.Find(1)!.Action);
        Assert.Empty(f.Llm.UserTexts);
    }

    [Fact]
    public async Task A_spoken_power_command_reaches_the_approval_system_and_is_never_approved_by_voice()
    {
        var (f, fakes) = await StartAsync(fail: _ => true);
        await using var _f = f;
        AddFakes(f);
        var raised = new List<(string Id, string Summary)>();
        f.Authority!.Raised += r => { lock (raised) { raised.Add((r.Id, r.Summary)); } };

        await SpeakAsync(fakes, "حط الكمبيوتر سليب");

        await ShellRig.Until(() => raised.Count == 1, 15);
        Assert.Equal("Power: sleep", raised[0].Summary);
        Assert.Empty(f.Executed);
        // Anything consequential is sent to Telegram or the Desktop: the voice says so and does not accept a spoken yes.
        await ShellRig.Until(() => fakes.Synthesizer.Said.Any(t => t.Contains("Telegram") || t.Contains("Desktop")), 15);

        await ShellRig.Until(() => fakes.Runtime!.Controller.State == VoiceState.AwaitingApproval, 15);
        await SpeakAsync(fakes, "نعم");
        await Task.Delay(400);
        Assert.Empty(f.Executed);

        // The owner decides on the existing surface; a denial runs nothing.
        Assert.True(f.Authority.Decide(raised[0].Id, false));
        await Task.Delay(200);
        Assert.Empty(f.Executed);
    }

    [Fact]
    public async Task A_speech_provider_failure_shows_a_neutral_notice_and_never_the_provider_body()
    {
        var (f, fakes) = await StartAsync();
        await using var _f = f;
        var (core, _) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => core.VoiceAvailable, 10);
        fakes.Recognizer.Throws = new VoiceProviderException(VoiceFailureKind.RateLimited, "RAW PROVIDER BODY key=sk-123", 429);

        await SpeakAsync(fakes, "افتح Calculator");

        await ShellRig.Until(() => core.Voice is { Notice.Length: > 0 }, 15);
        Assert.DoesNotContain("RAW", core.Voice!.Notice!);
        Assert.DoesNotContain("sk-123", core.Voice.Notice!);
        Assert.DoesNotContain("429", core.Voice.Notice!);
        Assert.True(f.App!.Service.Health().Online);
    }

    [Fact]
    public async Task The_assistant_identity_is_the_same_on_telegram_desktop_and_voice_with_no_model_and_memory_untouched()
    {
        var (f, fakes) = await StartAsync(fail: _ => true);
        await using var _f = f;
        f.Memory.Save(new Jarvis.Memory.MemoryCandidate(Jarvis.Memory.MemoryCategory.Preferences, "preferred_language", "Arabic", false), "test");
        var before = f.Memory.List().Select(m => (m.Key, m.Value)).OrderBy(m => m.Key).ToList();
        var (core, _) = await f.OpenDesktopAsync();

        await f.TelegramSays("من أنت؟");
        var telegram = f.LastTelegramText;
        var desktop = core.Submit("من أنا أكلم؟");
        await ShellRig.Until(() => desktop.IsFinished);
        await SpeakAsync(fakes, "من أنا أكلم؟");
        await ShellRig.Until(() => !fakes.Synthesizer.Said.IsEmpty, 15);

        Assert.Equal(AssistantIdentity.IntroArabic, telegram);
        Assert.Equal(AssistantIdentity.IntroArabic, desktop.Reply);
        Assert.Equal(AssistantIdentity.IntroArabic, fakes.Synthesizer.Said.First());
        Assert.Empty(f.Llm.UserTexts);
        Assert.Equal(before, f.Memory.List().Select(m => (m.Key, m.Value)).OrderBy(m => m.Key).ToList());
    }

    [Fact]
    public void The_production_voice_runtime_builds_without_any_key_and_opens_no_microphone()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jarvis-vr-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        var bridge = new VoiceBridge(new LocalApprovalGate());
        using var voice = VoiceRuntime.Create(_ => null, directory, new HttpClient(), bridge, _ => { });

        voice.Controller.Start();

        Assert.Equal(VoiceMode.Off, voice.Controller.Snapshot.Mode);
        Assert.False(voice.Controller.Snapshot.MicActive);
        Assert.False(VoiceProviderSettings.Load(_ => null).ElevenLabs.IsConfigured);
        try
        {
            Directory.Delete(directory, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task A_desktop_that_reconnects_mid_voice_sees_the_current_state_and_a_restart_leaves_no_capture_running()
    {
        var (f, fakes) = await StartAsync();
        await using var _f = f;
        var (core, runtime) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => core.Voice is { State: "WakeListening" }, 10);
        fakes.Runtime!.Command("ptt-start", null);
        await ShellRig.Until(() => core.Voice is { PushToTalk: true }, 10);

        await f.CloseDesktopAsync(runtime);
        var (again, _) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => again.Voice is { PushToTalk: true }, 10);

        fakes.Runtime.Command("ptt-stop", null);
        await f.App!.DisposeAsync();
        await ShellRig.Until(() => !fakes.Input.IsCapturing, 10);
        Assert.False(fakes.Input.IsCapturing);
    }
}
