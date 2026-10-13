using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.SystemControl;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

/// <summary>A system backend that changes nothing real: it records every call, so tests can prove exactly what was (not) done.</summary>
internal sealed class FakeSystem : ISystemBackend
{
    public AudioState? Audio = new(50, false);
    public BrightnessState Light = new(true, 70);
    public BatteryState Battery = new(true, 80, false, false, 120);
    public RadioState Wifi = new(true, true);
    public RadioState BluetoothRadio = new(true, true);
    public string? Ssid = "HomeNet";
    public bool Ethernet;
    public bool Internet = true;
    public ClipboardContent Clip = new(ClipboardKind.Text, "hello", false);
    public bool Hibernate = true;
    public SystemResult Next = SystemResult.Done;
    public int OperationDelayMs;
    public int ClipboardReads;
    public readonly List<string> Log = [];

    private readonly Dictionary<string, int> _active = [];
    public int MaxOverlapAll;
    public readonly Dictionary<string, int> MaxOverlapPerResource = [];
    private int _activeAll;

    private T Track<T>(string resource, string entry, Func<T> work)
    {
        lock (Log)
        {
            Log.Add(entry);
            _active[resource] = _active.GetValueOrDefault(resource) + 1;
            _activeAll++;
            MaxOverlapAll = Math.Max(MaxOverlapAll, _activeAll);
            MaxOverlapPerResource[resource] = Math.Max(MaxOverlapPerResource.GetValueOrDefault(resource), _active[resource]);
        }

        try
        {
            if (OperationDelayMs > 0)
            {
                Thread.Sleep(OperationDelayMs);
            }

            return work();
        }
        finally
        {
            lock (Log)
            {
                _active[resource]--;
                _activeAll--;
            }
        }
    }

    public AudioState? GetAudio() => Audio;

    public SystemResult SetVolume(int percent) => Track("audio", $"volume:{percent}", () =>
    {
        if (Next == SystemResult.Done && Audio is not null) { Audio = Audio with { Percent = percent }; }
        return Next;
    });

    public SystemResult SetMuted(bool muted) => Track("audio", $"mute:{muted}", () =>
    {
        if (Next == SystemResult.Done && Audio is not null) { Audio = Audio with { Muted = muted }; }
        return Next;
    });

    public BrightnessState GetBrightness() => Light;

    public SystemResult SetBrightness(int percent) => Track("brightness", $"brightness:{percent}", () =>
    {
        if (Next == SystemResult.Done) { Light = Light with { Percent = percent }; }
        return Next;
    });

    public BatteryState GetBattery() => Battery;

    public Task<NetworkState> GetNetworkAsync() => Task.FromResult(new NetworkState(Wifi, Ssid, Ethernet, BluetoothRadio, Internet));

    public Task<SystemResult> SetRadioAsync(bool wifi, bool on) => Task.FromResult(Track(wifi ? "wifi" : "bluetooth", $"{(wifi ? "wifi" : "bluetooth")}:{(on ? "on" : "off")}", () =>
    {
        if (Next == SystemResult.Done)
        {
            if (wifi) { Wifi = Wifi with { On = on }; } else { BluetoothRadio = BluetoothRadio with { On = on }; }
        }

        return Next;
    }));

    public ClipboardContent ReadClipboard(int maxCharacters)
    {
        Interlocked.Increment(ref ClipboardReads);
        return Clip.Kind == ClipboardKind.Text && Clip.Text.Length > maxCharacters ? Clip with { Text = Clip.Text[..maxCharacters], Truncated = true } : Clip;
    }

    public SystemResult WriteClipboard(string text) => Track("clipboard", "clipboard:set", () =>
    {
        if (Next == SystemResult.Done) { Clip = new ClipboardContent(ClipboardKind.Text, text, false); }
        return Next;
    });

    public SystemResult ClearClipboard() => Track("clipboard", "clipboard:clear", () =>
    {
        if (Next == SystemResult.Done) { Clip = new ClipboardContent(ClipboardKind.Empty, string.Empty, false); }
        return Next;
    });

    public SystemResult ShowNotification(string title, string body) => Track("notification", "notify", () => Next);

    public bool CanHibernate => Hibernate;

    public SystemResult Power(PowerKind kind) => Track("power", $"power:{kind}", () => Next);

    public int Count(string prefix) => Log.Count(l => l.StartsWith(prefix, StringComparison.Ordinal));
}

internal sealed class SystemGate : IApprovalGate
{
    public readonly List<ApprovalRequest> Requests = [];
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _asked = new();

    public Task AskedAsync() => _asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

    public void Decide(bool approved) => _decision.TrySetResult(approved);

    public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
    {
        lock (Requests) { Requests.Add(request); }
        _asked.TrySetResult();
        return new ApprovalDecision(request.CallId, request.Fingerprint, await _decision.Task, "id");
    }
}

public class SystemActionTests
{
    [Theory]
    [InlineData("audio.set|0")]
    [InlineData("audio.set|100")]
    [InlineData("audio.change|-10")]
    [InlineData("audio.mute")]
    [InlineData("brightness.set|60")]
    [InlineData("wifi.off")]
    [InlineData("bluetooth.on")]
    [InlineData("clipboard.clear")]
    [InlineData("power.restart")]
    [InlineData("clipboard.set\nhello\nworld")]
    [InlineData("notify\nTitle\nBody text")]
    public void Valid_actions_round_trip_exactly(string text)
    {
        var action = SystemAction.TryParse(text);
        Assert.NotNull(action);
        Assert.Equal(text, action!.Canonical);
    }

    [Theory]
    [InlineData("")]
    [InlineData("audio.set|101")]
    [InlineData("audio.set|-1")]
    [InlineData("audio.set|abc")]
    [InlineData("audio.change|0")]
    [InlineData("audio.change|101")]
    [InlineData("brightness.set|1000")]
    [InlineData("power.force-shutdown")]
    [InlineData("power.restart\nforce")]
    [InlineData("powershell -c calc")]
    [InlineData("registry.set|1")]
    [InlineData("clipboard.set\n")]
    [InlineData("notify\nonly a title")]
    [InlineData("notify\nA\nB\nC")]
    [InlineData("wifi.off|1")]
    public void Anything_else_is_not_an_action(string text) => Assert.Null(SystemAction.TryParse(text));

    [Fact]
    public void Risk_and_resources_follow_the_policy_table()
    {
        foreach (var low in new[] { "audio.set|10", "audio.mute", "audio.unmute", "brightness.set|10", "wifi.on", "bluetooth.on", "clipboard.set\nx", "notify\na\nb", "power.lock" })
        {
            Assert.Equal(SystemRisk.LowRisk, SystemAction.TryParse(low)!.Risk);
        }

        foreach (var gated in new[] { "wifi.off", "bluetooth.off", "clipboard.clear", "power.sleep", "power.hibernate", "power.restart", "power.shutdown" })
        {
            Assert.Equal(SystemRisk.ApprovalRequired, SystemAction.TryParse(gated)!.Risk);
        }

        Assert.Equal("system:audio", SystemAction.TryParse("audio.set|1")!.ResourceKey);
        Assert.Equal("system:wifi", SystemAction.TryParse("wifi.off")!.ResourceKey);
        Assert.Equal("system:power", SystemAction.TryParse("power.restart")!.ResourceKey);
    }

    [Fact]
    public void Audit_text_never_contains_clipboard_or_notification_content()
    {
        Assert.Equal("clipboard.set (text of 11 characters)", SystemAction.TryParse("clipboard.set" + (char)10 + "S3CR3T-1234")!.AuditText);
        Assert.DoesNotContain("S3CR3T", SystemAction.TryParse("clipboard.set\nS3CR3T-1234")!.AuditText);
        Assert.DoesNotContain("Secret", SystemAction.TryParse("notify\nSecret title\nSecret body")!.AuditText);
    }
}

public class SystemControlTests
{
    private static Harness World(FakeSystem system) => new(new RecordingProcesses(), system: system);

    private static string AuditText(Harness h) => string.Join("\n", h.AuditLines);

    [Fact]
    public async Task The_read_tool_reports_the_whole_system_state_compactly()
    {
        var system = new FakeSystem { Audio = new AudioState(42, true), Ethernet = false };
        using var h = World(system);
        var (brain, gate) = await Flow.Do(h, false, "get_system_controls", "{}");
        using var json = JsonDocument.Parse(Flow.Last(brain));

        Assert.Equal(0, gate.Asked);
        Assert.Equal(42, json.RootElement.GetProperty("volume").GetProperty("percent").GetInt32());
        Assert.True(json.RootElement.GetProperty("volume").GetProperty("muted").GetBoolean());
        Assert.Equal(70, json.RootElement.GetProperty("brightness").GetProperty("percent").GetInt32());
        Assert.Equal(80, json.RootElement.GetProperty("battery").GetProperty("percent").GetInt32());
        Assert.Equal("HomeNet", json.RootElement.GetProperty("wifi").GetProperty("network").GetString());
        Assert.Empty(h.AuditLines);
        Assert.Empty(system.Log);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(33)]
    [InlineData(100)]
    public async Task Setting_the_volume_runs_directly_through_the_protected_path_and_reports_the_real_result(int percent)
    {
        var system = new FakeSystem();
        using var h = World(system);
        var (brain, gate) = await Flow.Do(h, false, "set_volume", $"{{\"percent\":{percent}}}");

        Assert.Equal(0, gate.Asked);
        Assert.Equal([$"volume:{percent}"], system.Log);
        Assert.Contains($"volume {percent}%", Flow.Last(brain));
        Assert.Equal("SystemControl", Flow.Capabilities(h));
        Assert.Contains($"audio.set|{percent}", AuditText(h));
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal(["completed"], h.Scalars("SELECT state FROM executions"));
    }

    [Theory]
    [InlineData(50, 10, 60)]
    [InlineData(50, -5, 45)]
    [InlineData(95, 10, 100)]
    [InlineData(3, -10, 0)]
    public async Task Relative_changes_are_bounded_to_the_valid_range(int from, int change, int expected)
    {
        var system = new FakeSystem { Audio = new AudioState(from, false) };
        using var h = World(system);
        await Flow.Do(h, false, "set_volume", $"{{\"change\":{change}}}");
        Assert.Equal([$"volume:{expected}"], system.Log);
        Assert.Equal(expected, system.Audio!.Percent);
    }

    [Fact]
    public async Task Mute_and_unmute_run_directly_and_bad_requests_change_nothing()
    {
        var system = new FakeSystem();
        using var h = World(system);
        await Flow.Do(h, false, "set_volume", "{\"mute\":\"mute\"}");
        Assert.True(system.Audio!.Muted);
        await Flow.Do(h, false, "set_volume", "{\"mute\":\"unmute\"}");
        Assert.False(system.Audio.Muted);

        var count = system.Log.Count;
        Assert.False(h.Registry.Validate(new ToolCall("1", "set_volume", "{\"percent\":150}")) is ToolValidation.Valid);
        Assert.False(h.Registry.Validate(new ToolCall("1", "set_volume", "{\"percent\":-1}")) is ToolValidation.Valid);
        var (both, _) = await Flow.Do(h, false, "set_volume", "{\"percent\":10,\"change\":5}");
        var (none, _) = await Flow.Do(h, false, "set_volume", "{}");
        var (odd, _) = await Flow.Do(h, false, "set_volume", "{\"mute\":\"explode\"}");
        Assert.All(new[] { both, none, odd }, b => Assert.Contains("error", Flow.Last(b)));
        Assert.Equal(count, system.Log.Count);
    }

    [Fact]
    public async Task A_refusal_by_windows_is_never_reported_as_success()
    {
        var system = new FakeSystem { Next = SystemResult.Refused };
        using var h = World(system);
        var (brain, _) = await Flow.Do(h, false, "set_volume", "{\"percent\":20}");

        Assert.Contains("error", Flow.Last(brain));
        Assert.Contains("Nothing was changed", Flow.Last(brain));
        Assert.DoesNotContain("HRESULT", Flow.Last(brain));
        Assert.Equal(50, system.Audio!.Percent);
    }

    [Fact]
    public async Task Brightness_works_where_supported_and_is_a_clean_not_supported_elsewhere()
    {
        var supported = new FakeSystem();
        using (var h = World(supported))
        {
            await Flow.Do(h, false, "set_brightness", "{\"percent\":60}");
            await Flow.Do(h, false, "set_brightness", "{\"change\":10}");
            Assert.Equal(["brightness:60", "brightness:70"], supported.Log);
            Assert.False(h.Registry.Validate(new ToolCall("1", "set_brightness", "{\"percent\":101}")) is ToolValidation.Valid);
        }

        var unsupported = new FakeSystem { Light = new BrightnessState(false, 0) };
        using var h2 = World(unsupported);
        var (brain, gate) = await Flow.Do(h2, false, "set_brightness", "{\"percent\":60}");
        Assert.Contains("لا يدعم التحكم في السطوع", Flow.Last(brain));
        Assert.Equal(0, gate.Asked);
        Assert.Empty(unsupported.Log);
        Assert.Empty(h2.AuditLines);
    }

    [Fact]
    public async Task Hardware_that_rejects_brightness_is_not_reported_as_changed()
    {
        var system = new FakeSystem { Next = SystemResult.Failed };
        using var h = World(system);
        var (brain, _) = await Flow.Do(h, false, "set_brightness", "{\"percent\":10}");
        Assert.Contains("error", Flow.Last(brain));
        Assert.Equal(70, system.Light.Percent);
    }

    [Fact]
    public async Task Lock_needs_no_approval_but_sleep_restart_hibernate_and_shutdown_do()
    {
        var system = new FakeSystem();
        using var h = World(system);
        var (_, lockGate) = await Flow.Do(h, false, "power_action", "{\"action\":\"lock\"}");
        Assert.Equal(0, lockGate.Asked);
        Assert.Equal(["power:Lock"], system.Log);

        foreach (var action in new[] { "sleep", "hibernate", "restart", "shutdown" })
        {
            var (_, denied) = await Flow.Do(h, false, "power_action", $"{{\"action\":\"{action}\"}}");
            Assert.Equal(1, denied.Asked);
        }

        Assert.Equal(["power:Lock"], system.Log);
    }

    [Theory]
    [InlineData("sleep", PowerKind.Sleep)]
    [InlineData("restart", PowerKind.Restart)]
    [InlineData("shutdown", PowerKind.Shutdown)]
    [InlineData("hibernate", PowerKind.Hibernate)]
    public async Task An_approved_power_action_runs_exactly_once_and_offers_no_force_option(string action, PowerKind kind)
    {
        var system = new FakeSystem();
        using var h = World(system);
        var (brain, gate) = await Flow.Do(h, true, "power_action", $"{{\"action\":\"{action}\"}}");

        Assert.Equal(1, gate.Asked);
        Assert.Equal([$"power:{kind}"], system.Log);
        Assert.Contains("success", Flow.Last(brain));
        Assert.Equal("SystemControl", Flow.Capabilities(h));
        Assert.Contains($"power.{action}", AuditText(h));
        var tool = h.Registry.Tools.Single(t => t.Name == "power_action");
        Assert.DoesNotContain(tool.Parameters, p => p.Name.Contains("force", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_approval_prompt_names_the_exact_action()
    {
        var system = new FakeSystem();
        using var h = World(system);
        var gate = new SystemGate();
        var turn = new BrainService(new ScriptLlm(Flow.Call("power_action", "{\"action\":\"restart\"}"), Flow.Say("ok")), h.Registry, gate).RespondAsync("restart");
        await gate.AskedAsync();

        Assert.Equal("Restart this PC?", gate.Requests.Single().Description);
        Assert.Empty(system.Log);
        gate.Decide(false);
        await turn;
        Assert.Empty(system.Log);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task Hibernate_that_is_not_enabled_is_refused_before_anyone_is_asked()
    {
        var system = new FakeSystem { Hibernate = false };
        using var h = World(system);
        var (brain, gate) = await Flow.Do(h, true, "power_action", "{\"action\":\"hibernate\"}");
        Assert.Equal(0, gate.Asked);
        Assert.Contains("error", Flow.Last(brain));
        Assert.Empty(system.Log);
    }

    [Fact]
    public async Task Unknown_power_actions_and_force_variants_are_rejected()
    {
        var system = new FakeSystem();
        using var h = World(system);
        var (a, _) = await Flow.Do(h, true, "power_action", "{\"action\":\"force-shutdown\"}");
        var (b, _) = await Flow.Do(h, true, "power_action", "{\"action\":\"logoff\"}");
        Assert.Contains("error", Flow.Last(a));
        Assert.Contains("error", Flow.Last(b));
        Assert.Empty(system.Log);
        Assert.False(h.Registry.Validate(new ToolCall("1", "power_action", "{\"action\":\"restart\",\"force\":true}")) is ToolValidation.Valid);
    }

    [Fact]
    public async Task Wifi_and_bluetooth_turn_on_directly_and_off_only_with_approval()
    {
        var system = new FakeSystem { Wifi = new RadioState(true, false), BluetoothRadio = new RadioState(true, false) };
        using var h = World(system);
        var (_, on) = await Flow.Do(h, false, "set_radio", "{\"device\":\"wifi\",\"state\":\"on\"}");
        await Flow.Do(h, false, "set_radio", "{\"device\":\"bluetooth\",\"state\":\"on\"}");
        Assert.Equal(0, on.Asked);
        Assert.Equal(["wifi:on", "bluetooth:on"], system.Log);

        var (_, deniedWifi) = await Flow.Do(h, false, "set_radio", "{\"device\":\"wifi\",\"state\":\"off\"}");
        var (_, deniedBt) = await Flow.Do(h, false, "set_radio", "{\"device\":\"bluetooth\",\"state\":\"off\"}");
        Assert.Equal(1, deniedWifi.Asked);
        Assert.Equal(1, deniedBt.Asked);
        Assert.Equal(["wifi:on", "bluetooth:on"], system.Log);

        var (brain, approved) = await Flow.Do(h, true, "set_radio", "{\"device\":\"wifi\",\"state\":\"off\"}");
        Assert.Equal(1, approved.Asked);
        Assert.Equal(["wifi:on", "bluetooth:on", "wifi:off"], system.Log);
        Assert.Contains("Wi-Fi is off", Flow.Last(brain));
    }

    [Fact]
    public async Task Turning_wifi_off_warns_when_it_is_the_only_connection()
    {
        var system = new FakeSystem { Ethernet = false, Internet = true };
        using var h = World(system);
        var gate = new SystemGate();
        var turn = new BrainService(new ScriptLlm(Flow.Call("set_radio", "{\"device\":\"wifi\",\"state\":\"off\"}"), Flow.Say("ok")), h.Registry, gate).RespondAsync("طفّي الواي فاي");
        await gate.AskedAsync();

        var text = gate.Requests.Single().Description;
        Assert.StartsWith("Turn off Wi-Fi? This may disconnect remote access to JARVIS.", text);
        Assert.Contains("only active connection", text);
        gate.Decide(false);
        await turn;
        Assert.Empty(system.Log);
    }

    [Fact]
    public async Task Missing_radio_hardware_is_a_clean_failure_before_any_approval()
    {
        var system = new FakeSystem { BluetoothRadio = new RadioState(false, false) };
        using var h = World(system);
        var (brain, gate) = await Flow.Do(h, true, "set_radio", "{\"device\":\"bluetooth\",\"state\":\"off\"}");
        Assert.Equal(0, gate.Asked);
        Assert.Contains("Bluetooth", Flow.Last(brain));
        Assert.Empty(system.Log);
        var (bad, _) = await Flow.Do(h, true, "set_radio", "{\"device\":\"airplane\",\"state\":\"on\"}");
        Assert.Contains("error", Flow.Last(bad));
    }

    [Fact]
    public async Task The_clipboard_is_read_only_on_explicit_request_and_bounded()
    {
        var secret = "S3CR3T-" + new string('x', 6_000);
        var system = new FakeSystem { Clip = new ClipboardContent(ClipboardKind.Text, secret, false) };
        using var h = World(system);

        await Flow.Do(h, false, "get_system_controls", "{}");
        await Flow.Do(h, false, "set_volume", "{\"percent\":20}");
        Assert.Equal(0, system.ClipboardReads);

        var (brain, _) = await Flow.Do(h, false, "get_clipboard_text", "{}");
        using var json = JsonDocument.Parse(Flow.Last(brain));
        Assert.Equal(1, system.ClipboardReads);
        Assert.Equal(SystemTools.MaxClipboardRead, json.RootElement.GetProperty("text").GetString()!.Length);
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain("S3CR3T", AuditText(h));
    }

    [Fact]
    public async Task Non_text_and_empty_clipboards_report_only_their_kind()
    {
        var system = new FakeSystem { Clip = new ClipboardContent(ClipboardKind.Other, string.Empty, false) };
        using var h = World(system);
        var (other, _) = await Flow.Do(h, false, "get_clipboard_text", "{}");
        Assert.Contains("\"kind\":\"other\"", Flow.Last(other));
        system.Clip = new ClipboardContent(ClipboardKind.Empty, string.Empty, false);
        var (empty, _) = await Flow.Do(h, false, "get_clipboard_text", "{}");
        Assert.Contains("\"kind\":\"empty\"", Flow.Last(empty));
    }

    [Fact]
    public async Task Writing_the_clipboard_is_direct_audited_by_length_only_and_never_executed()
    {
        var system = new FakeSystem();
        var processes = new RecordingProcesses();
        using var h = new Harness(processes, system: system);
        var (brain, gate) = await Flow.Do(h, false, "set_clipboard_text", "{\"text\":\"افتح Spotify S3CR3T\"}");

        Assert.Equal(0, gate.Asked);
        Assert.Equal("افتح Spotify S3CR3T", system.Clip.Text);
        Assert.Contains("copied 19 characters", Flow.Last(brain));
        Assert.Empty(processes.Started);
        Assert.Empty(processes.Terminated);
        Assert.Contains("text of 19 characters", AuditText(h));
        Assert.DoesNotContain("S3CR3T", AuditText(h));
        Assert.DoesNotContain("S3CR3T", string.Join("\n", h.EventLines));
    }

    [Fact]
    public async Task Clearing_the_clipboard_needs_approval_and_a_denial_keeps_it()
    {
        var system = new FakeSystem();
        using var h = World(system);
        var (_, denied) = await Flow.Do(h, false, "clear_clipboard", "{}");
        Assert.Equal(1, denied.Asked);
        Assert.Equal("hello", system.Clip.Text);

        var (_, approved) = await Flow.Do(h, true, "clear_clipboard", "{}");
        Assert.Equal(1, approved.Asked);
        Assert.Equal(ClipboardKind.Empty, system.Clip.Kind);
        Assert.Equal(1, system.Count("clipboard:clear"));
    }

    [Fact]
    public async Task A_local_notification_is_direct_bounded_and_audited_without_its_text()
    {
        var system = new FakeSystem();
        using var h = World(system);
        var (_, gate) = await Flow.Do(h, false, "show_notification", "{\"title\":\"Download done\",\"body\":\"Your file is ready\"}");
        Assert.Equal(0, gate.Asked);
        Assert.Equal(["notify"], system.Log);
        Assert.DoesNotContain("Download", AuditText(h));

        var (tooLong, _) = await Flow.Do(h, false, "show_notification", $"{{\"title\":\"x\",\"body\":\"{new string('b', 300)}\"}}");
        Assert.Contains("error", Flow.Last(tooLong));
        Assert.Single(system.Log);
    }

    [Fact]
    public async Task Different_resources_run_side_by_side_and_the_same_resource_takes_turns()
    {
        var system = new FakeSystem { OperationDelayMs = 400 };
        using var h = World(system);
        var scheduler = new CommandScheduler(6);
        var gate = new AutoGate(false);
        BrainService Cmd(string tool, string args) => new(new ScriptLlm(Flow.Call(tool, args), Flow.Say("ok")), h.Registry, gate);

        var handles = new[]
        {
            scheduler.Submit(ct => Cmd("set_volume", "{\"percent\":20}").RespondAsync("a", ct)),
            scheduler.Submit(ct => Cmd("set_volume", "{\"percent\":80}").RespondAsync("b", ct)),
            scheduler.Submit(ct => Cmd("set_clipboard_text", "{\"text\":\"x\"}").RespondAsync("c", ct)),
            scheduler.Submit(ct => Cmd("set_brightness", "{\"percent\":30}").RespondAsync("d", ct)),
        };
        await Task.WhenAll(handles.Select(x => x.Completion)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, system.MaxOverlapPerResource["audio"]);
        Assert.True(system.MaxOverlapAll >= 2, $"expected overlap across resources, saw {system.MaxOverlapAll}");
        Assert.Equal(4, h.Scalars("SELECT json_extract(json, '$.state') FROM tasks").Count(s => s == "SUCCEEDED"));
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task A_pending_power_approval_blocks_nothing()
    {
        var system = new FakeSystem();
        using var h = World(system);
        var scheduler = new CommandScheduler(1);
        var gate = new SystemGate();
        var slotGate = new SlotReleasingApprovalGate(gate);

        var shutdown = scheduler.Submit(ct => new BrainService(new ScriptLlm(Flow.Call("power_action", "{\"action\":\"shutdown\"}"), Flow.Say("ok")), h.Registry, slotGate).RespondAsync("طفي الجهاز", ct));
        await gate.AskedAsync();

        var status = scheduler.Submit(ct => new BrainService(new ScriptLlm(Flow.Call("get_system_controls", "{}"), Flow.Say("fine")), h.Registry, new AutoGate(false)).RespondAsync("status", ct));
        var volume = scheduler.Submit(ct => new BrainService(new ScriptLlm(Flow.Call("set_volume", "{\"percent\":33}"), Flow.Say("done")), h.Registry, new AutoGate(false)).RespondAsync("33", ct));
        await Task.WhenAll(status.Completion, volume.Completion).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.False(shutdown.Completion.IsCompleted);
        Assert.Equal(["volume:33"], system.Log);

        gate.Decide(false);
        await shutdown.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["volume:33"], system.Log);
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task One_failing_command_does_not_affect_the_others()
    {
        var system = new FakeSystem { BluetoothRadio = new RadioState(false, false) };
        using var h = World(system);
        var scheduler = new CommandScheduler(4);
        var results = new Dictionary<string, string>();
        var jobs = new[] { ("bt", "set_radio", "{\"device\":\"bluetooth\",\"state\":\"on\"}"), ("vol", "set_volume", "{\"percent\":10}"), ("clip", "set_clipboard_text", "{\"text\":\"ok\"}") }
            .Select(job => scheduler.Submit(async ct =>
            {
                var brain = new BrainService(new ScriptLlm(Flow.Call(job.Item2, job.Item3), Flow.Say("x")), h.Registry, new AutoGate(false));
                await brain.RespondAsync(job.Item1, ct);
                lock (results) { results[job.Item1] = Flow.Last(brain); }
            })).ToArray();
        await Task.WhenAll(jobs.Select(j => j.Completion)).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains("error", results["bt"]);
        Assert.Contains("success", results["vol"]);
        Assert.Contains("success", results["clip"]);
        await scheduler.StopAsync();
    }
}

public class SystemControlTelegramTests
{
    [Fact]
    public async Task A_restart_approval_pressed_many_times_restarts_exactly_once_and_typed_yes_never_approves()
    {
        var system = new FakeSystem();
        using var harness = new Harness(new RecordingProcesses(), system: system);
        using var rig = new TelegramRig(new CountingLlm(TelegramRig.Call("power_action", "{\"action\":\"restart\"}"), TelegramRig.Say("done")), harness);

        var turn = rig.Transport.HandleAsync(TelegramRig.Text("ريستارت الجهاز"), default);
        var request = await rig.Api.WaitForButtonsAsync();
        Assert.Contains("Restart this PC?", request.Text);

        await rig.Transport.HandleAsync(TelegramRig.Text("yes"), default).WaitAsync(TimeSpan.FromSeconds(10));
        await rig.Transport.HandleAsync(TelegramRig.Text("نعم"), default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(system.Log);

        var approve = request.Buttons![0].Data;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => rig.Transport.HandleAsync(TelegramRig.Press(approve), default))));
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["power:Restart"], system.Log);
    }

    [Fact]
    public async Task Denying_a_shutdown_in_telegram_has_zero_effect()
    {
        var system = new FakeSystem();
        using var harness = new Harness(new RecordingProcesses(), system: system);
        using var rig = new TelegramRig(new CountingLlm(TelegramRig.Call("power_action", "{\"action\":\"shutdown\"}"), TelegramRig.Say("ok, not doing it")), harness);

        var turn = rig.Transport.HandleAsync(TelegramRig.Text("طفي الجهاز"), default);
        var request = await rig.Api.WaitForButtonsAsync();
        await rig.Transport.HandleAsync(TelegramRig.Press(request.Buttons![1].Data), default);
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(system.Log);
        Assert.Equal(["Denied"], harness.Scalars("SELECT state FROM pending_approvals"));
    }
}
