using Jarvis.Brain;
using Jarvis.Infrastructure.Desktop;

namespace Jarvis.Infrastructure.Tests;

public class ContextIsolationTests
{
    private static (DesktopRig Rig, NativeWindow Spotify, NativeWindow Code) TwoApps()
    {
        var rig = new DesktopRig();
        var spotify = rig.Add("Spotify Premium", "Spotify");
        var code = rig.Add("main.cs - Visual Studio Code", "Code");
        return (rig, spotify, code);
    }

    private static IDisposable In(DesktopControl desktop, string id)
    {
        desktop.BeginCommand(id);
        return CommandScope.Begin(id);
    }

    private static string Application(WindowResolution resolution) => ((WindowResolution.Unique)resolution).Window.Application;

    [Fact]
    public void Concurrent_commands_keep_their_own_current_target()
    {
        var (rig, _, _) = TwoApps();
        var d = rig.Desktop;
        d.BeginCommand("A");
        d.BeginCommand("B");
        using (CommandScope.Begin("A")) { d.Resolve("Spotify"); }
        using (CommandScope.Begin("B")) { d.Resolve("Visual Studio Code"); }

        using (CommandScope.Begin("A")) { Assert.Equal("Spotify", Application(d.Resolve(null))); }
        using (CommandScope.Begin("B")) { Assert.Equal("Visual Studio Code", Application(d.Resolve(null))); }
        using (CommandScope.Begin("A")) { Assert.Equal("Spotify", Application(d.Resolve(null))); }
    }

    [Fact]
    public void Completion_order_never_decides_the_target_two_concurrent_results_stay_ambiguous()
    {
        var (rig, _, _) = TwoApps();
        var d = rig.Desktop;
        d.BeginCommand("A");
        d.BeginCommand("B");
        using (CommandScope.Begin("A")) { d.Resolve("Spotify"); }
        using (CommandScope.Begin("B")) { d.Resolve("Visual Studio Code"); }
        d.EndCommand("B");
        d.EndCommand("A");

        using var c = In(d, "C");
        var ambiguous = Assert.IsType<WindowResolution.AmbiguousApplications>(d.Resolve(null));
        Assert.Equal(["Spotify", "Visual Studio Code"], ambiguous.Names.Order());
    }

    [Fact]
    public void Sequential_commands_use_the_most_recent_target()
    {
        var (rig, _, _) = TwoApps();
        var d = rig.Desktop;
        using (In(d, "A")) { d.Resolve("Spotify"); }
        d.EndCommand("A");
        using (In(d, "B")) { d.Resolve("Visual Studio Code"); }
        d.EndCommand("B");

        using var c = In(d, "C");
        Assert.Equal("Visual Studio Code", Application(d.Resolve(null)));
    }

    [Fact]
    public void A_follow_up_binds_to_a_still_running_open_and_resolves_once_its_window_exists()
    {
        var rig = new DesktopRig();
        var d = rig.Desktop;
        using (In(d, "A")) { d.DeclareApplication("Spotify"); }

        using (In(d, "B"))
        {
            Assert.Equal("Spotify", d.ImpliedApplication());
            Assert.IsType<WindowResolution.NotFound>(d.Resolve(null));
            rig.Add("Spotify Premium", "Spotify");
            Assert.Equal("Spotify", Application(d.Resolve(null)));
        }
    }

    [Fact]
    public void A_follow_up_after_the_referenced_command_completed_uses_its_published_target()
    {
        var (rig, _, _) = TwoApps();
        var d = rig.Desktop;
        using (In(d, "A")) { d.DeclareApplication("Spotify"); d.ConfirmApplication("Spotify"); }
        d.EndCommand("A");

        using var b = In(d, "B");
        Assert.Equal("Spotify", Application(d.Resolve(null)));
    }

    [Fact]
    public void Two_running_opens_make_a_bare_pronoun_ambiguous_and_an_explicit_name_still_wins()
    {
        var (rig, _, _) = TwoApps();
        var d = rig.Desktop;
        using (In(d, "A")) { d.DeclareApplication("Spotify"); }
        using (In(d, "B")) { d.DeclareApplication("Visual Studio Code"); }

        using var c = In(d, "C");
        Assert.IsType<WindowResolution.AmbiguousApplications>(d.Resolve(null));
        Assert.Null(d.ImpliedApplication());
        Assert.Equal("Spotify", Application(d.Resolve("Spotify")));
        Assert.Equal("Spotify", Application(d.Resolve(null)));
    }

    [Fact]
    public void Expired_context_fails_closed()
    {
        var (rig, _, _) = TwoApps();
        var d = rig.Desktop;
        using (In(d, "A")) { d.Resolve("Spotify"); }
        d.EndCommand("A");
        rig.Time.Advance(TimeSpan.FromMinutes(16));

        using var b = In(d, "B");
        Assert.IsType<WindowResolution.NotFound>(d.Resolve(null));
    }

    [Fact]
    public void A_command_that_never_confirmed_its_target_publishes_nothing()
    {
        var rig = new DesktopRig();
        var d = rig.Desktop;
        using (In(d, "A")) { d.DeclareApplication("Spotify"); }
        d.EndCommand("A");

        using var b = In(d, "B");
        Assert.IsType<WindowResolution.NotFound>(d.Resolve(null));
        Assert.Null(d.ImpliedApplication());
    }

    [Fact]
    public void A_published_window_that_is_gone_fails_closed()
    {
        var (rig, spotify, _) = TwoApps();
        var d = rig.Desktop;
        using (In(d, "A")) { d.Resolve("Spotify"); }
        d.EndCommand("A");
        rig.Windows.Windows.Remove(spotify);

        using var b = In(d, "B");
        Assert.IsType<WindowResolution.NotFound>(d.Resolve(null));
    }

    [Fact]
    public async Task A_denied_command_executes_nothing_and_leaves_a_sensible_context()
    {
        var (rig, spotify, _) = TwoApps();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (_, gate) = await Flow.Do(h, false, "close_application", "{\"target\":\"Spotify\"}");
        Assert.Equal(1, gate.Asked);
        Assert.True(rig.Windows.Exists(spotify.Handle));

        var (brain, _) = await Flow.Do(h, false, "maximize_window", "{}");
        Assert.Contains("success", Flow.Last(brain));
        Assert.Contains($"maximize {spotify.Handle}", rig.Windows.Log);
    }

    [Fact]
    public async Task A_bare_follow_up_waits_for_the_one_application_being_opened()
    {
        var rig = new DesktopRig();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var started = new ManualResetEventSlim();
        var proceed = new ManualResetEventSlim();
        rig.Processes.OnStart = () => { started.Set(); proceed.Wait(TimeSpan.FromSeconds(20)); rig.Add("Spotify Premium", "Spotify"); };
        var scheduler = new CommandScheduler(4);
        var gate = new AutoGate(false);

        var open = scheduler.Submit(ct => new BrainService(new ScriptLlm(Flow.Call("open_application", "{\"name\":\"Spotify\"}"), Flow.Say("ok")), h.Registry, gate).RespondAsync("افتح Spotify", ct));
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        var maximize = scheduler.Submit(ct => new BrainService(new ScriptLlm(Flow.Call("maximize_window", "{}"), Flow.Say("ok")), h.Registry, gate).RespondAsync("كبره", ct));
        await Task.Delay(200);
        Assert.False(maximize.Completion.IsCompleted);

        proceed.Set();
        await Task.WhenAll(open.Completion, maximize.Completion).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(rig.Windows.Log, l => l.StartsWith("maximize"));
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task A_bare_follow_up_with_two_applications_being_opened_asks_instead_of_guessing()
    {
        var rig = new DesktopRig();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var startedCount = 0;
        var proceed = new ManualResetEventSlim();
        rig.Processes.OnStart = () => { Interlocked.Increment(ref startedCount); proceed.Wait(TimeSpan.FromSeconds(20)); };
        var scheduler = new CommandScheduler(4);
        var gate = new AutoGate(false);
        BrainService Open(string app) => new(new ScriptLlm(Flow.Call("open_application", $"{{\"name\":\"{app}\"}}"), Flow.Say("ok")), h.Registry, gate);

        var a = scheduler.Submit(ct => Open("Spotify").RespondAsync("افتح Spotify", ct));
        var b = scheduler.Submit(ct => Open("Visual Studio Code").RespondAsync("افتح Code", ct));
        for (var i = 0; i < 300 && Volatile.Read(ref startedCount) < 2; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(2, startedCount);

        var follow = new BrainService(new ScriptLlm(Flow.Call("maximize_window", "{}"), Flow.Say("which one?")), h.Registry, gate);
        await follow.RespondAsync("كبره");
        Assert.Contains("Several applications", Flow.Last(follow));
        Assert.DoesNotContain(rig.Windows.Log, l => l.StartsWith("maximize"));

        proceed.Set();
        await Task.WhenAll(a.Completion, b.Completion).WaitAsync(TimeSpan.FromSeconds(30));
        await scheduler.StopAsync();
    }
}
