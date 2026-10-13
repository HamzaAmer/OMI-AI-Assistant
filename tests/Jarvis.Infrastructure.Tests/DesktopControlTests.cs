using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

public class WindowDiscoveryTests
{
    private static NativeWindow Raw(string title, int pid, string className = "Chrome_WidgetWin_1", bool visible = true, bool cloaked = false, bool tool = false, bool owned = false, int width = 800, int height = 600) =>
        new(9000 + pid, pid, title, className, visible, cloaked, tool, owned, width, height, WindowState.Normal);

    [Fact]
    public void Only_ordinary_visible_application_windows_are_listed_and_noise_is_filtered()
    {
        var rig = new DesktopRig();
        rig.Add("Spotify Premium", "Spotify");
        rig.Add("Discord | #general", "Discord");
        rig.Add("Totally Unknown Program", "mystery");
        rig.Add("Minimized thing", "Notepad", state: WindowState.Minimized);

        // Noise that must never be listed.
        foreach (var (raw, process) in new (NativeWindow, string)[]
                 {
                     (Raw("hidden", 2001, visible: false), "Spotify"),
                     (Raw("cloaked", 2002, cloaked: true), "Spotify"),
                     (Raw("toolwin", 2003, tool: true), "Spotify"),
                     (Raw("owned", 2004, owned: true), "Spotify"),
                     (Raw("zero", 2005, width: 0, height: 0), "Spotify"),
                     (Raw(string.Empty, 2006), "Spotify"),
                     (Raw("Program Manager", 2007, "Progman"), "explorer"),
                     (Raw("Taskbar", 2008, "Shell_TrayWnd"), "explorer"),
                     (Raw("Shell internals", 2009, "SomeShellClass"), "explorer"),
                 })
        {
            rig.Windows.Windows.Add(raw);
            rig.Processes.Processes.Add(new ProcessInfo(process, raw.Pid, 1, 1));
        }

        rig.Add("Documents", "explorer", "CabinetWClass");
        var titles = rig.Desktop.Windows().Select(w => w.Title).ToArray();
        Assert.Equal(["Spotify Premium", "Discord | #general", "Totally Unknown Program", "Minimized thing", "Documents"], titles);
    }

    [Fact]
    public void Shells_security_surfaces_system_tools_and_jarvis_itself_are_never_listed()
    {
        var rig = new DesktopRig(ownPid: 4242);
        rig.Add("Spotify", "Spotify");
        rig.Add("Windows PowerShell", "powershell");
        rig.Add("Terminal", "WindowsTerminal");
        rig.Add("Command Prompt", "cmd");
        rig.Add("Registry Editor", "regedit");
        rig.Add("Task Manager", "Taskmgr");
        rig.Add("Windows Security", "SecurityHealthUI");
        rig.Add("User Account Control", "consent");
        rig.Add("Sign in to Windows", "someapp");
        rig.Add("JARVIS", "Jarvis.Host", pid: 4242);
        rig.Add("Settings", "SystemSettings");
        Assert.Equal(["Spotify"], rig.Desktop.Windows().Select(w => w.Title).ToArray());
        Assert.IsType<WindowResolution.Restricted>(rig.Desktop.Resolve("powershell"));
        Assert.IsType<WindowResolution.NotFound>(rig.Desktop.Resolve("User Account Control"));
    }

    [Fact]
    public void Windows_are_associated_with_their_application_and_ids_are_opaque()
    {
        var rig = new DesktopRig();
        var spotify = rig.Add("Spotify Premium", "Spotify");
        rig.Add("Odd", "mystery");
        var windows = rig.Desktop.Windows();
        var first = windows.Single(w => w.Handle == spotify.Handle);
        Assert.Equal("Spotify", first.Application);
        Assert.Equal(TestApps.IdOf("Spotify"), first.ApplicationId);
        Assert.Equal("mystery", windows.Single(w => w.Title == "Odd").Application);
        Assert.All(windows, w => Assert.Matches("^win-[0-9a-f]{8}$", w.Id));
        Assert.Equal(first.Id, rig.Desktop.Windows().Single(w => w.Handle == spotify.Handle).Id);
    }

    [Fact]
    public void Several_windows_of_one_application_are_ambiguous_and_never_guessed()
    {
        var rig = new DesktopRig();
        rig.Add("Project A - Visual Studio Code", "Code");
        rig.Add("Project B - Visual Studio Code", "Code");
        rig.Add("Discord", "Discord");
        var ambiguous = Assert.IsType<WindowResolution.AmbiguousWindows>(rig.Desktop.Resolve("vs code"));
        Assert.Equal(2, ambiguous.Windows.Count);
        Assert.IsType<WindowResolution.Unique>(rig.Desktop.Resolve("discord"));
        Assert.Equal(2, rig.Desktop.Applications().Count);
        Assert.Equal(2, rig.Desktop.Applications().Single(a => a.Application == "Visual Studio Code").Windows);
    }

    [Fact]
    public void A_stale_window_reference_resolves_to_nothing_and_changes_nothing()
    {
        var rig = new DesktopRig();
        var native = rig.Add("Spotify", "Spotify");
        var id = rig.Desktop.Windows().Single().Id;
        Assert.IsType<WindowResolution.Unique>(rig.Desktop.Resolve(id));

        rig.Windows.Windows.Remove(native);
        Assert.IsType<WindowResolution.NotFound>(rig.Desktop.Resolve(id));
        Assert.Equal(DesktopOutcome.TargetGone, rig.Desktop.Focus(id));
        Assert.Equal(DesktopOutcome.TargetGone, rig.Desktop.Close(id));
        Assert.Empty(rig.Windows.Log);

        // A forged or malformed id is not a window either.
        Assert.IsType<WindowResolution.NotFound>(rig.Desktop.Resolve("win-deadbeef"));
        Assert.Null(rig.Desktop.WindowById("1234"));
        Assert.Null(rig.Desktop.WindowById("win-zzzzzzzz"));
    }

    [Fact]
    public void Focus_minimize_maximize_and_restore_change_the_window_state_through_the_window_system()
    {
        var rig = new DesktopRig();
        var native = rig.Add("Spotify", "Spotify");
        var id = rig.Desktop.Windows().Single().Id;

        Assert.Equal(DesktopOutcome.Done, rig.Desktop.Minimize(id));
        Assert.Equal(WindowState.Minimized, rig.Desktop.Windows().Single().State);
        Assert.Equal(DesktopOutcome.Done, rig.Desktop.Focus(id));
        Assert.True(rig.Desktop.Windows().Single().Active);
        Assert.Equal(WindowState.Normal, rig.Desktop.Windows().Single().State);
        Assert.Equal(DesktopOutcome.Done, rig.Desktop.Maximize(id));
        Assert.Equal(WindowState.Maximized, rig.Desktop.Windows().Single().State);
        Assert.Equal(DesktopOutcome.Done, rig.Desktop.Restore(id));
        Assert.Equal(WindowState.Normal, rig.Desktop.Windows().Single().State);

        rig.Windows.FocusWorks = false;
        Assert.Equal(DesktopOutcome.Failed, rig.Desktop.Focus(id));
        Assert.Contains($"focus {native.Handle}", rig.Windows.Log);
    }

    [Fact]
    public void Recent_context_resolves_a_missing_target_only_while_unambiguous_and_fresh()
    {
        var rig = new DesktopRig();
        rig.Add("Spotify", "Spotify");
        rig.Add("Discord", "Discord");
        Assert.IsType<WindowResolution.NotFound>(rig.Desktop.Resolve(null));

        var spotify = Assert.IsType<WindowResolution.Unique>(rig.Desktop.Resolve("spotify"));
        Assert.Equal(spotify.Window.Id, Assert.IsType<WindowResolution.Unique>(rig.Desktop.Resolve(null)).Window.Id);

        rig.Time.Advance(TimeSpan.FromMinutes(16));
        Assert.IsType<WindowResolution.NotFound>(rig.Desktop.Resolve(null));

        rig.Desktop.Resolve("spotify");
        rig.Windows.Windows.Clear();
        Assert.IsType<WindowResolution.NotFound>(rig.Desktop.Resolve(null));
    }
}

public class DesktopActionTests
{
    private static LlmResponse Call(string tool, string args) => new(null, [new ToolCall("c1", tool, args)], "t/model");

    private static LlmResponse Say(string text) => new(text, [], "t/model");

    private sealed class CapturingGate(bool approve, Action? beforeAnswer = null) : IApprovalGate
    {
        public readonly List<ApprovalRequest> Requests = [];

        public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            beforeAnswer?.Invoke();
            return Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, approve));
        }
    }

    internal static string[] Audit(Harness h) =>
        [.. h.AuditLines.Select(l => JsonDocument.Parse(l).RootElement).Where(a => a.GetProperty("record").GetString() == "intent").Select(a => a.GetProperty("capability").GetString()!)];

    internal static string LastTool(BrainService brain) => brain.History.Last(m => m.Role == ChatRole.Tool).Content!;

    [Theory]
    [InlineData("focus_window", "FocusWindow")]
    [InlineData("minimize_window", "MinimizeWindow")]
    [InlineData("maximize_window", "MaximizeWindow")]
    [InlineData("restore_window", "RestoreWindow")]
    public async Task Window_arrangement_needs_no_tap_but_is_audited_through_the_protected_path(string tool, string capability)
    {
        var rig = new DesktopRig();
        var native = rig.Add("Spotify Premium", "Spotify", state: tool == "restore_window" ? WindowState.Minimized : WindowState.Normal);
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new AutoGate(false);
        var brain = new BrainService(new ScriptLlm(Call(tool, "{\"target\":\"Spotify\"}"), Say("done")), h.Registry, gate);
        await brain.RespondAsync("do it");

        Assert.Equal(0, gate.Asked);
        Assert.Single(rig.Windows.Log, l => l.EndsWith(native.Handle.ToString()));
        Assert.Equal([capability], Audit(h));
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal(["completed"], h.Scalars("SELECT state FROM executions"));
        Assert.DoesNotContain(native.Handle.ToString(), LastTool(brain));
    }

    [Fact]
    public async Task A_missing_target_uses_the_window_just_used_and_an_unknown_window_changes_nothing()
    {
        var rig = new DesktopRig();
        rig.Add("Spotify", "Spotify");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        await new BrainService(new ScriptLlm(Call("focus_window", "{\"target\":\"Spotify\"}"), Say("x")), h.Registry, new AutoGate(false)).RespondAsync("go to spotify");
        await new BrainService(new ScriptLlm(Call("maximize_window", "{}"), Say("x")), h.Registry, new AutoGate(false)).RespondAsync("maximize it");
        Assert.Equal(["FocusWindow", "MaximizeWindow"], Audit(h));
        Assert.Equal(WindowState.Maximized, rig.Desktop.Windows().Single().State);

        var before = rig.Windows.Log.Count;
        await new BrainService(new ScriptLlm(Call("minimize_window", "{\"target\":\"nosuchapp\"}"), Say("x")), h.Registry, new AutoGate(false)).RespondAsync("minimize");
        await new BrainService(new ScriptLlm(Call("minimize_window", "{\"target\":\"win-deadbeef\"}"), Say("x")), h.Registry, new AutoGate(false)).RespondAsync("minimize");
        Assert.Equal(before, rig.Windows.Log.Count);
        Assert.Equal(2, Audit(h).Length);
    }

    [Fact]
    public async Task Several_windows_make_a_window_action_ask_instead_of_acting()
    {
        var rig = new DesktopRig();
        rig.Add("Project A - Visual Studio Code", "Code");
        rig.Add("Project B - Visual Studio Code", "Code");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var brain = new BrainService(new ScriptLlm(Call("minimize_window", "{\"target\":\"VS Code\"}"), Say("which?")), h.Registry, new AutoGate(true));
        await brain.RespondAsync("minimize vs code");
        Assert.Empty(rig.Windows.Log);
        Assert.Contains("Project A", LastTool(brain));
        Assert.Contains("Project B", LastTool(brain));
        Assert.Empty(Audit(h));
    }

    [Fact]
    public async Task A_denied_graceful_close_has_zero_effect()
    {
        var rig = new DesktopRig();
        rig.Add("Spotify", "Spotify");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new CapturingGate(false);
        var brain = new BrainService(new ScriptLlm(Call("close_application", "{\"target\":\"Spotify\"}"), Say("ok")), h.Registry, gate);
        await brain.RespondAsync("سكر Spotify");

        Assert.Single(gate.Requests);
        Assert.Equal("Close Spotify", gate.Requests[0].Description);
        Assert.Empty(rig.Windows.Log);
        Assert.Empty(rig.Processes.Terminated);
        Assert.Empty(h.AuditLines);
        Assert.Empty(h.Scalars("SELECT id FROM tasks"));
    }

    [Fact]
    public async Task An_approved_close_asks_the_window_nicely_and_never_terminates_a_process()
    {
        var rig = new DesktopRig();
        var native = rig.Add("Spotify", "Spotify");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var brain = new BrainService(new ScriptLlm(Call("close_application", "{\"target\":\"Spotify\"}"), Say("closed")), h.Registry, new AutoGate(true));
        await brain.RespondAsync("close spotify");

        Assert.Equal([$"close {native.Handle}"], rig.Windows.Log);
        Assert.Empty(rig.Windows.Windows);
        Assert.Empty(rig.Processes.Terminated);
        Assert.Equal(["CloseWindow"], Audit(h));
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
    }

    [Fact]
    public async Task When_the_application_refuses_to_close_it_is_reported_and_never_forced()
    {
        var rig = new DesktopRig();
        rig.Windows.CloseWorks = false;
        var native = rig.Add("Untitled - Notepad", "notepad");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var brain = new BrainService(new ScriptLlm(Call("close_application", "{\"target\":\"Notepad\"}"), Say("it is asking to save")), h.Registry, new AutoGate(true));
        await brain.RespondAsync("close notepad");

        Assert.Contains("did not close", LastTool(brain));
        Assert.Contains("Nothing was forced", LastTool(brain));
        Assert.Single(rig.Windows.Log);
        Assert.Empty(rig.Processes.Terminated);
        Assert.True(rig.Windows.Exists(native.Handle));
        Assert.Equal(["CloseWindow"], Audit(h));
    }

    [Fact]
    public async Task Closing_an_application_with_several_windows_asks_which_one_before_any_approval()
    {
        var rig = new DesktopRig();
        rig.Add("Project A - Visual Studio Code", "Code");
        rig.Add("Project B - Visual Studio Code", "Code");
        rig.Add("Settings - Visual Studio Code", "Code");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new CapturingGate(true);
        var brain = new BrainService(new ScriptLlm(Call("close_application", "{\"target\":\"VS Code\"}"), Say("which one?")), h.Registry, gate);
        await brain.RespondAsync("سكر VS Code");

        Assert.Empty(gate.Requests);
        Assert.Empty(rig.Windows.Log);
        Assert.Contains("3 matching windows", LastTool(brain));
        Assert.Contains("Project A", LastTool(brain));
        Assert.Contains("scope 'all' with count 3", LastTool(brain));
    }

    [Fact]
    public async Task Closing_all_windows_needs_the_exact_count_and_shows_it_in_the_approval()
    {
        var rig = new DesktopRig();
        for (var i = 0; i < 3; i++)
        {
            rig.Add($"Project {i} - Visual Studio Code", "Code");
        }

        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var wrong = new CapturingGate(true);
        await new BrainService(new ScriptLlm(Call("close_application", "{\"target\":\"VS Code\",\"scope\":\"all\",\"count\":2}"), Say("x")), h.Registry, wrong).RespondAsync("close all");
        Assert.Empty(wrong.Requests);
        Assert.Empty(rig.Windows.Log);

        var gate = new CapturingGate(true);
        await new BrainService(new ScriptLlm(Call("close_application", "{\"target\":\"VS Code\",\"scope\":\"all\",\"count\":3}"), Say("done")), h.Registry, gate).RespondAsync("close all");
        Assert.Equal("Close all 3 windows of Visual Studio Code", Assert.Single(gate.Requests).Description);
        Assert.Equal(3, rig.Windows.Log.Count(l => l.StartsWith("close ")));
        Assert.Empty(rig.Windows.Windows);
        Assert.Equal(["CloseAllWindows"], Audit(h));
    }

    [Fact]
    public async Task An_approval_for_all_windows_cannot_be_used_if_the_window_set_changed_afterwards()
    {
        var rig = new DesktopRig();
        rig.Add("A - Visual Studio Code", "Code");
        rig.Add("B - Visual Studio Code", "Code");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new CapturingGate(true, () => rig.Add("C - Visual Studio Code", "Code"));
        var brain = new BrainService(new ScriptLlm(Call("close_application", "{\"target\":\"VS Code\",\"scope\":\"all\",\"count\":2}"), Say("x")), h.Registry, gate);
        await brain.RespondAsync("close all");

        Assert.Empty(rig.Windows.Log);
        Assert.Equal(3, rig.Windows.Windows.Count);
        Assert.Empty(rig.Processes.Terminated);
    }

    [Fact]
    public async Task Protected_surfaces_cannot_be_controlled_through_any_window_tool()
    {
        var rig = new DesktopRig();
        rig.Add("Windows PowerShell", "powershell");
        rig.Add("User Account Control", "consent");
        rig.Add("Terminal", "WindowsTerminal");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        foreach (var (tool, target) in new[] { ("focus_window", "PowerShell"), ("minimize_window", "User Account Control"), ("close_application", "Windows Terminal"), ("maximize_window", "cmd") })
        {
            await new BrainService(new ScriptLlm(Call(tool, $"{{\"target\":\"{target}\"}}"), Say("x")), h.Registry, new AutoGate(true)).RespondAsync("do it");
        }

        Assert.Empty(rig.Windows.Log);
        Assert.Empty(h.AuditLines);
        Assert.Empty(rig.Processes.Terminated);
    }

    [Fact]
    public async Task Force_terminate_remains_a_separate_approval_gated_action_and_close_never_escalates_to_it()
    {
        var rig = new DesktopRig();
        rig.Windows.CloseWorks = false;
        var native = rig.Add("Untitled - Notepad", "notepad", pid: 4242);
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new AutoGate(true);
        var brain = new BrainService(new ScriptLlm(Call("close_application", "{\"target\":\"Notepad\"}"), Say("it stayed open")), h.Registry, gate);
        await brain.RespondAsync("close notepad");
        Assert.Equal(1, gate.Asked);
        Assert.Empty(rig.Processes.Terminated);

        // Only a fresh, explicit force-terminate request (and its own approval) can do it.
        var force = new AutoGate(false);
        await new BrainService(new ScriptLlm(Call("terminate_process", "{\"name\":\"notepad\"}"), Say("x")), h.Registry, force).RespondAsync("kill notepad");
        Assert.Equal(1, force.Asked);
        Assert.Empty(rig.Processes.Terminated);
        Assert.True(rig.Windows.Exists(native.Handle));
    }
}
