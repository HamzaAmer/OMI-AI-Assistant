using Omi.Brain;
using Omi.Ipc;
using Omi.Memory;
using Omi.Shell;

namespace Omi.Shell.Tests;

internal sealed class CcBrain : IRuntimeBrain
{
    public IBrainObserver? Observer { get; set; }

    public Task<BrainReply> RespondAsync(string text, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<BrainReply> InvokeToolAsync(string label, string tool, string argumentsJson, CancellationToken cancellationToken) => throw new NotSupportedException();
}

internal sealed class CcSubmitter : ICommandSubmitter
{
    public readonly List<Func<CancellationToken, Task>> Work = [];

    public Action Submit(Func<CancellationToken, Task> work)
    {
        Work.Add(work);
        return () => { };
    }
}

internal sealed class CcApprovals : IApprovalAuthority
{
    public readonly List<(string Id, bool Approve)> Decisions = [];

    public event Action<ApprovalRaised>? Raised;

    public event Action<string, ApprovalCardState>? Resolved;

    public bool Decide(string id, bool approve)
    {
        Decisions.Add((id, approve));
        Resolved?.Invoke(id, approve ? ApprovalCardState.Approved : ApprovalCardState.Denied);
        return true;
    }

    public void Raise(string id, string summary, string commandId = "") => Raised?.Invoke(new ApprovalRaised(id, summary, commandId, DateTimeOffset.UtcNow.AddMinutes(5)));
}

internal sealed class CcStatus : IStatusSource
{
    public StatusSnapshot Next { get; set; } = new();

    public Task<StatusSnapshot> ReadAsync(bool full, CancellationToken cancellationToken) => Task.FromResult(Next);
}

internal sealed class CcRuns : IRunSource
{
    public readonly List<RunRow> Rows = [];

    public event Action? Changed;

    public IReadOnlyList<RunRow> Items() => Rows;

    public Task<bool> ActAsync(int reference, string action, string? text = null, CancellationToken cancellationToken = default) => Task.FromResult(true);

    public void Fire() => Changed?.Invoke();
}

internal sealed class CcVoice : IVoiceControl
{
    public readonly List<string> Sent = [];

    public void Send(string action, string? value = null) => Sent.Add(action);
}

internal sealed class CcAgent : IAgentSource
{
    public event Action? Changed;

    public event Action<string>? NoticeRaised;

    public AgentSnapshotDto? Snapshot { get; set; }

    public AgentSnapshotDto? Current() => Snapshot;

    public void Notice(string text) => NoticeRaised?.Invoke(text);

    public Task<bool> SetFocusAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<bool> ResolveLoopAsync(int reference, CancellationToken cancellationToken = default) => Task.FromResult(true);

    public void Fire() => Changed?.Invoke();
}

internal sealed class CcMemory : IMemoryPanel
{
    public event Action? Changed;

    public IReadOnlyList<MemoryRow> Rows { get; set; } = [];

    public IReadOnlyList<MemoryRow> Items() => Rows;

    public void Fire() => Changed?.Invoke();

    public MemoryImportPreview Prepare(string fileName, string json) => MemoryImportPreview.Failed(fileName, "not used");

    public void Discard(string token)
    {
    }

    public void Forget(MemoryCategory category, string key)
    {
    }
}

/// <summary>A shell core wired to fakes only (no runtime, no provider, no real system action) with the Command Center view-model on top.</summary>
internal sealed class CcRig
{
    public readonly CcSubmitter Submitter = new();
    public readonly CcApprovals Approvals = new();
    public readonly CcStatus Status = new();
    public readonly CcRuns Runs = new();
    public readonly CcVoice VoiceControl = new();
    public readonly CcAgent Agent = new();
    public readonly CcMemory Memory = new();
    public readonly ShellCore Core;
    public readonly CommandCenterViewModel Center;

    public CcRig(bool voice = true, bool runs = true, bool agent = false, bool memory = false)
    {
        Core = new ShellCore(
            new CcBrain(),
            Submitter,
            Approvals,
            new ImmediateDispatcher(),
            new ShellCoreOptions
            {
                Status = Status,
                Runs = runs ? Runs : null,
                VoiceControl = voice ? VoiceControl : null,
                AgentSource = agent ? Agent : null,
                MemoryPanel = memory ? Memory : null,
            });
        Center = new CommandCenterViewModel(Core);
    }

    public static VoiceDto Voice(string state, string mode = "Listening", bool pushToTalk = false, bool available = true) => new(
        available, state, mode, "Ok", "Ready", "Ok", "Ok", "Ok", "Ok", "Ok", "hey omi", "open downloads", "Opening Downloads.", null,
        true, pushToTalk, "Test microphone", "Test speakers", "en", true, 0, 0, 0, 0, 0, 0, 0, 0, [], []);
}

public class CommandCenterTests
{
    [Fact]
    public void The_dashboard_loads_on_Home_with_deliberate_empty_states_and_no_invented_data()
    {
        var rig = new CcRig(agent: true, memory: true);
        rig.Agent.Snapshot = new AgentSnapshotDto(null, [], [], [], [], string.Empty);
        rig.Agent.Fire();

        Assert.Equal(CommandModule.Home, rig.Center.Module);
        Assert.True(rig.Center.IsHome);
        Assert.False(rig.Center.HasMeters);
        Assert.Empty(rig.Center.Meters);
        Assert.False(rig.Center.HasContext);
        Assert.False(rig.Center.HasMemory);
        Assert.False(rig.Center.HasPendingApprovals);
        Assert.Empty(rig.Center.RecentFiles);
        Assert.Contains("No agent tasks yet", rig.Center.RunsEmptyText);
        Assert.False(string.IsNullOrEmpty(rig.Center.Clock));
        Assert.Equal("Ready", rig.Center.CoreStatusText);
    }

    [Fact]
    public async Task Telemetry_shows_only_real_readings_and_a_sparkline_only_after_enough_real_samples()
    {
        var rig = new CcRig();
        rig.Status.Next = new StatusSnapshot { CpuPercent = 21, RamPercent = 55, RamText = "17 / 32 GB", StoragePercent = 63, StorageText = "C: 63%", WifiText = "Office" };

        await rig.Core.RefreshAsync();

        Assert.Equal(["CPU", "Memory", "Storage", "Wi-Fi"], rig.Center.Meters.Select(m => m.Label).ToArray());
        Assert.Null(rig.Center.Meters.Single(m => m.Key == "wifi").Percent);
        Assert.DoesNotContain(rig.Center.Meters, m => m.Key is "battery" or "volume" or "brightness");
        Assert.False(rig.Center.Meters.Single(m => m.Key == "cpu").HasHistory);

        for (var i = 1; i < CommandCenterViewModel.MinSparkSamples; i++)
        {
            rig.Status.Next = new StatusSnapshot { CpuPercent = 21 + i, RamPercent = 55 };
            await rig.Core.RefreshAsync();
        }

        var cpu = rig.Center.Meters.Single(m => m.Key == "cpu");
        Assert.True(cpu.HasHistory);
        Assert.Equal(CommandCenterViewModel.MinSparkSamples, cpu.History.Count);
        Assert.All(cpu.History, v => Assert.InRange(v, 21, 30));
    }

    [Fact]
    public void Voice_state_drives_the_core_status_and_the_core_click_follows_the_voice_mode()
    {
        var rig = new CcRig();
        rig.Core.SetVoice(CcRig.Voice("WakeListening"));
        Assert.Equal(OrbState.Idle, rig.Center.CoreState);

        rig.Core.SetVoice(CcRig.Voice("Listening"));
        Assert.Equal(OrbState.Listening, rig.Center.CoreState);
        Assert.Equal("Listening", rig.Center.CoreStatusText);

        rig.Core.SetVoice(CcRig.Voice("Transcribing"));
        Assert.Equal("Transcribing", rig.Center.CoreStatusText);

        rig.Core.SetVoice(CcRig.Voice("Speaking"));
        Assert.Equal("Speaking", rig.Center.CoreStatusText);
        Assert.Contains("talk to interrupt", rig.Center.CoreHint);
        rig.Center.CoreActivate();
        Assert.Equal(["stop-speaking"], rig.VoiceControl.Sent);

        rig.VoiceControl.Sent.Clear();
        rig.Core.SetVoice(CcRig.Voice("WakeListening"));
        rig.Center.CoreActivate();
        rig.Core.SetVoice(CcRig.Voice("Listening", pushToTalk: true));
        rig.Center.CoreActivate();
        Assert.Equal(["ptt-start", "ptt-stop"], rig.VoiceControl.Sent);

        rig.VoiceControl.Sent.Clear();
        rig.Core.SetVoice(CcRig.Voice("Off", mode: "Off"));
        rig.Center.CoreActivate();
        Assert.Equal(["enable"], rig.VoiceControl.Sent);

        rig.VoiceControl.Sent.Clear();
        rig.Core.SetVoice(CcRig.Voice("Muted", mode: "Mute"));
        rig.Center.CoreActivate();
        Assert.Empty(rig.VoiceControl.Sent);
    }

    [Fact]
    public void The_core_click_does_nothing_when_no_voice_runtime_is_reported()
    {
        var rig = new CcRig(voice: false);

        rig.Center.CoreActivate();

        Assert.Empty(rig.VoiceControl.Sent);
        Assert.Contains("not available", rig.Center.CoreHint);
        Assert.Equal("Voice · unavailable", rig.Center.VoiceChipText);
        Assert.Equal(AiAvailability.Unavailable, rig.Center.VoiceLevel);
    }

    [Fact]
    public void The_voice_panel_reports_what_the_runtime_says_and_nothing_else()
    {
        var rig = new CcRig();
        rig.Core.SetVoice(CcRig.Voice("WakeListening"));

        Assert.Equal("Voice · ready", rig.Center.VoiceChipText);
        Assert.Contains(rig.Center.VoiceDetails, l => l.Label == "Speech output" && l.Value.StartsWith("Ok", StringComparison.Ordinal));
        Assert.Contains(rig.Center.VoiceDetails, l => l.Label == "Wake word" && l.Value.Contains("hey omi", StringComparison.Ordinal));
        Assert.Contains("open downloads", rig.Core.VoiceLine);
        Assert.Contains("Opening Downloads", rig.Core.VoiceSaid);
        Assert.DoesNotContain(rig.Center.VoiceDetails, l => l.Value.Contains("key", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AI_health_updates_the_top_bar_and_its_details_never_carry_raw_errors()
    {
        var rig = new CcRig();
        Assert.Equal(AiAvailability.Available, rig.Core.Ai);

        rig.Core.NoteProviderLine("groq -> cerebras (resting)");
        Assert.Equal(AiAvailability.Degraded, rig.Core.Ai);
        Assert.Equal("AI · degraded", rig.Core.AiText);
        Assert.Contains("groq -> cerebras", rig.Center.AiDetail);

        rig.Core.NoteProviderLine("answered by none");
        Assert.Equal(AiAvailability.Unavailable, rig.Core.Ai);

        rig.Core.NoteProviderLine("groq ok; 120 ms");
        Assert.Equal(AiAvailability.Available, rig.Core.Ai);
        Assert.False(rig.Center.AiDetailsOpen);
        rig.Center.ToggleAiDetailsCommand.Execute(null);
        Assert.True(rig.Center.AiDetailsOpen);
    }

    [Fact]
    public void An_agent_run_updates_the_panel_with_status_progress_origin_and_the_question_when_it_needs_one()
    {
        var rig = new CcRig();
        rig.Runs.Rows.Add(new RunRow(1, "Find the largest files", "Running", "desktop", 2, 5, "Listing Downloads", null, "Listed 61 entries", null));
        rig.Runs.Rows.Add(new RunRow(2, "Plan next week", "WaitingInput", "telegram", 1, 4, null, "Which day?", null, null));
        rig.Runs.Rows.Add(new RunRow(3, "Tidy the folder", "Completed", "voice", 4, 4, null, null, "Done", "Moved 12 files."));
        rig.Runs.Fire();

        var runs = rig.Core.AgentRuns;
        Assert.Equal(3, runs.Count);
        var running = runs[0];
        Assert.Equal("Running", running.Status);
        Assert.Equal("desktop", running.Origin);
        Assert.Equal(40, running.ProgressPercent);
        Assert.Equal("Listing Downloads", running.CurrentStep);
        Assert.Equal("Listed 61 entries", running.LatestEvent);
        Assert.True(running.IsLive);

        var waiting = runs[1];
        Assert.True(waiting.IsWaitingInput);
        Assert.Equal("Which day?", waiting.Question);
        Assert.Equal("Needs your answer", waiting.StatusText);

        var done = runs[2];
        Assert.False(done.IsLive);
        Assert.Equal("Moved 12 files.", done.Result);

        Assert.Equal(2, rig.Center.ActiveRunCount);
        Assert.Equal("2 agent tasks", rig.Center.ActiveRunsText);
        Assert.Equal(string.Empty, rig.Center.RunsEmptyText);
    }

    [Fact]
    public void Agent_tasks_say_so_when_the_runtime_offers_none()
    {
        var rig = new CcRig(runs: false);

        Assert.Contains("not available", rig.Center.RunsEmptyText);
        Assert.Equal(string.Empty, rig.Center.ActiveRunsText);
    }

    [Fact]
    public void A_pending_approval_appears_in_the_approval_center_turns_the_core_amber_and_clears_when_decided_through_its_button()
    {
        var rig = new CcRig();
        rig.Approvals.Raise("a1", "Move 4 old installers to the Recycle Bin?");

        var card = Assert.Single(rig.Center.PendingApprovals);
        Assert.True(rig.Center.HasPendingApprovals);
        Assert.Equal("1 approval waiting", rig.Center.PendingApprovalsText);
        Assert.Equal(OrbState.WaitingApproval, rig.Center.CoreState);
        Assert.True(rig.Center.CoreIsWarning);
        Assert.Equal("Waiting for approval", rig.Center.CoreStatusText);
        Assert.Contains("Recycle Bin", card.Summary);

        card.ApproveCommand.Execute(null);

        Assert.Equal([("a1", true)], rig.Approvals.Decisions);
        Assert.Empty(rig.Center.PendingApprovals);
        Assert.False(rig.Center.HasPendingApprovals);
        Assert.False(rig.Center.CoreIsWarning);
    }

    [Fact]
    public void Several_approvals_stack_and_deny_goes_through_the_same_authority()
    {
        var rig = new CcRig();
        rig.Approvals.Raise("a1", "Close Notepad?");
        rig.Approvals.Raise("a2", "اغلق المتصفح؟");

        Assert.Equal(2, rig.Center.PendingApprovals.Count);
        Assert.Equal("2 approvals waiting", rig.Center.PendingApprovalsText);

        rig.Center.PendingApprovals[1].DenyCommand.Execute(null);

        Assert.Equal([("a2", false)], rig.Approvals.Decisions);
        Assert.Equal("a1", Assert.Single(rig.Center.PendingApprovals).Id);
    }

    [Fact]
    public void The_command_bar_sends_through_the_existing_path_and_opens_the_conversation()
    {
        var rig = new CcRig();
        var composer = new ComposerViewModel(rig.Core) { Text = "what is on my screen" };

        Assert.True(composer.CanSend);
        var command = composer.Send();

        Assert.NotNull(command);
        Assert.Single(rig.Submitter.Work);
        var entry = Assert.Single(rig.Core.Conversation);
        Assert.Equal("what is on my screen", entry.OwnerText);
        Assert.Equal(CommandOrigin.Desktop, entry.Origin);
        Assert.Equal(string.Empty, composer.Text);
    }

    [Fact]
    public void A_command_and_its_reply_never_open_the_conversation_and_are_summarised_in_one_bounded_line()
    {
        var rig = new CcRig();
        Assert.False(rig.Center.HasLatest);
        var observer = (IBrainObserver)rig.Core;

        observer.CommandStarted("c1", "what is on my screen", CommandOrigin.Desktop);

        Assert.False(rig.Center.ChatOpen);
        Assert.True(rig.Center.HasLatest);
        Assert.Same(rig.Core.Conversation.Single(), rig.Center.LatestCommand);

        observer.CommandFinished("c1", new BrainReply(new string('x', 600), false, false, null, 0));

        Assert.False(rig.Center.ChatOpen);
        Assert.True(rig.Center.LatestSummary.Length <= 181);
        Assert.EndsWith("…", rig.Center.LatestSummary);

        rig.Center.ToggleChatCommand.Execute(null);
        Assert.True(rig.Center.ChatOpen);
    }

    [Fact]
    public void Telegram_origin_messages_appear_in_the_history_without_taking_over_Home()
    {
        var rig = new CcRig();

        ((IBrainObserver)rig.Core).CommandStarted("c1", "ping from my phone", "telegram");

        var entry = Assert.Single(rig.Core.Conversation);
        Assert.True(entry.FromTelegram);
        Assert.Equal("ping from my phone", entry.OwnerText);
        Assert.False(rig.Center.ChatOpen);
        Assert.True(rig.Center.IsHome);
        Assert.StartsWith("Telegram · ", rig.Center.LatestSummary);
        rig.Center.ToggleChatCommand.Execute(null);
        Assert.True(rig.Center.ChatOpen);
        Assert.Single(rig.Core.Conversation);
    }

    [Fact]
    public void The_core_hint_names_only_what_a_click_really_does()
    {
        var rig = new CcRig();
        rig.Core.SetOnline(true);

        rig.Core.SetVoice(CcRig.Voice("Off", mode: "Off"));
        Assert.Equal("Voice off — click Core to enable", rig.Center.CoreHint);
        Assert.False(rig.Center.VoiceInStandby);
        rig.Center.CoreActivate();
        Assert.Equal(["enable"], rig.VoiceControl.Sent);

        // Standby: voice is on and only the wake phrase is heard. A click on the Core is a shortcut that wakes it at once.
        rig.VoiceControl.Sent.Clear();
        rig.Core.SetVoice(CcRig.Voice("WakeListening"));
        Assert.Equal("Standby — say 'Hey Omi'", rig.Center.CoreHint);
        Assert.True(rig.Center.VoiceInStandby);
        rig.Center.CoreActivate();
        Assert.Equal(["ptt-start"], rig.VoiceControl.Sent);

        rig.Core.SetVoice(CcRig.Voice("WakeListening") with { WakeWord = "Unavailable" });
        Assert.Equal("Standby — wake word unavailable, click Core", rig.Center.CoreHint);

        rig.Core.SetVoice(CcRig.Voice("Listening"));
        Assert.Equal("Listening…", rig.Center.CoreHint);
        Assert.False(rig.Center.VoiceInStandby);

        rig.Core.SetVoice(CcRig.Voice("Transcribing"));
        Assert.Equal("Transcribing…", rig.Center.CoreHint);

        rig.Core.SetVoice(CcRig.Voice("Thinking"));
        Assert.Equal("Processing…", rig.Center.CoreHint);

        rig.Core.SetVoice(CcRig.Voice("Speaking"));
        Assert.Equal("Speaking — talk to interrupt", rig.Center.CoreHint);
        rig.VoiceControl.Sent.Clear();
        rig.Center.CoreActivate();
        Assert.Equal(["stop-speaking"], rig.VoiceControl.Sent);

        rig.Core.SetVoice(CcRig.Voice("Muted", mode: "Mute"));
        Assert.Contains("muted", rig.Center.CoreHint);

        rig.Core.SetOnline(false);
        Assert.Equal("Runtime offline", rig.Center.CoreHint);
    }

    [Fact]
    public void The_standby_control_moves_between_voice_off_standby_and_back_with_the_existing_voice_commands()
    {
        var rig = new CcRig();
        rig.Core.SetOnline(true);

        // Off → standby (voice on, only the wake phrase is heard).
        rig.Core.SetVoice(CcRig.Voice("Off", mode: "Off"));
        rig.Center.ToggleStandbyCommand.Execute(null);
        Assert.Equal(["enable"], rig.VoiceControl.Sent);

        // Standby → fully off: the privacy state, no microphone and no wake detection.
        rig.VoiceControl.Sent.Clear();
        rig.Core.SetVoice(CcRig.Voice("WakeListening"));
        Assert.True(rig.Center.VoiceInStandby);
        rig.Center.ToggleStandbyCommand.Execute(null);
        Assert.Equal(["disable"], rig.VoiceControl.Sent);

        // A conversation in progress → back to standby.
        rig.VoiceControl.Sent.Clear();
        rig.Core.SetVoice(CcRig.Voice("Speaking"));
        rig.Center.ToggleStandbyCommand.Execute(null);
        Assert.Equal(["sleep"], rig.VoiceControl.Sent);

        // No voice runtime: nothing to ask.
        var none = new CcRig(voice: false);
        none.Center.ToggleStandbyCommand.Execute(null);
        Assert.Empty(none.VoiceControl.Sent);
    }

    [Fact]
    public void Standby_off_and_listening_are_three_different_core_states_each_from_the_runtime()
    {
        var rig = new CcRig();
        rig.Core.SetOnline(true);

        rig.Core.SetVoice(CcRig.Voice("Off", mode: "Off"));
        var off = (rig.Center.VoiceInStandby, rig.Center.CoreVisualState);
        rig.Core.SetVoice(CcRig.Voice("WakeListening"));
        var standby = (rig.Center.VoiceInStandby, rig.Center.CoreVisualState);
        rig.Core.SetVoice(CcRig.Voice("Listening"));
        var listening = (rig.Center.VoiceInStandby, rig.Center.CoreVisualState);
        rig.Core.SetVoice(CcRig.Voice("Interrupted"));
        var interrupted = rig.Center.CoreVisualState;

        Assert.Equal((false, CoreVisualState.Idle), off);
        Assert.Equal((true, CoreVisualState.Idle), standby);
        Assert.Equal((false, CoreVisualState.Listening), listening);
        // The owner talking over OMI is being listened to, so the Core says so.
        Assert.Equal(CoreVisualState.Listening, interrupted);
    }

    [Fact]
    public void File_results_from_any_command_are_listed_newest_first_in_the_Files_module()
    {
        var rig = new CcRig();
        var first = rig.Core.Submit("find big files");
        first.Files.Add(new FileResultItem("Harbor.exe", "C:\\Downloads", "C:\\Downloads\\Harbor.exe", "231 MB", "2 days ago", "exe", false));
        var second = rig.Core.Submit("find pictures");
        second.Files.Add(new FileResultItem("cat.png", "C:\\Pictures", "C:\\Pictures\\cat.png", "1 MB", "today", "image", false));

        Assert.Equal(["cat.png", "Harbor.exe"], rig.Center.RecentFiles.Select(f => f.Name).ToArray());
    }

    [Fact]
    public void Arabic_and_mixed_text_flow_through_the_command_center_without_failing()
    {
        var rig = new CcRig(memory: true);
        rig.Memory.Rows = [new MemoryRow(MemoryCategory.Preferences, "language", "يفضل العربية and English")];
        rig.Memory.Fire();
        var command = rig.Core.Submit("افتح مجلد التنزيلات من فضلك");
        rig.Approvals.Raise("ar1", "نقل الملفات إلى سلة المحذوفات؟");

        Assert.True(command.OwnerRtl);
        var card = Assert.Single(rig.Center.PendingApprovals);
        Assert.True(card.SummaryRtl);
        rig.Center.MemoryQuery = "العربية";
        Assert.True(rig.Center.HasMemory);
        rig.Center.MemoryQuery = "no such thing";
        Assert.False(rig.Center.HasMemory);
        rig.Center.MemoryQuery = string.Empty;
        Assert.True(rig.Center.HasMemory);
        Assert.Contains("يفضل", rig.Center.IdentitySummary);
    }

    [Fact]
    public void The_layout_follows_the_window_width_in_three_steps()
    {
        var rig = new CcRig();

        rig.Center.SetWidth(920);
        Assert.Equal(LayoutMode.Compact, rig.Center.Layout);
        Assert.False(rig.Center.ShowSidePanels);

        rig.Center.SetWidth(1200);
        Assert.Equal(LayoutMode.Regular, rig.Center.Layout);
        Assert.True(rig.Center.ShowSidePanels);
        Assert.Equal(300, rig.Center.SidePanelWidth);

        rig.Center.SetWidth(1920);
        Assert.Equal(LayoutMode.Wide, rig.Center.Layout);
        Assert.Equal(340, rig.Center.SidePanelWidth);
    }

    [Fact]
    public void A_disconnected_runtime_shows_offline_on_the_core_and_the_top_bar()
    {
        var rig = new CcRig();
        rig.Core.SetOnline(true);
        Assert.Equal("Runtime · connected", rig.Center.RuntimeText);

        rig.Core.SetOnline(false);

        Assert.Equal(OrbState.Offline, rig.Center.CoreState);
        Assert.Equal("Offline", rig.Center.CoreStatusText);
        Assert.Equal("Runtime · offline", rig.Center.RuntimeText);
        Assert.False(rig.Center.RuntimeOnline);
        Assert.Equal(AiAvailability.Unavailable, rig.Center.RuntimeLevel);
    }

    [Theory]
    [InlineData(OrbState.Idle, CoreVisualState.Idle)]
    [InlineData(OrbState.Listening, CoreVisualState.Listening)]
    [InlineData(OrbState.Transcribing, CoreVisualState.Thinking)]
    [InlineData(OrbState.Thinking, CoreVisualState.Thinking)]
    [InlineData(OrbState.Executing, CoreVisualState.Executing)]
    [InlineData(OrbState.Speaking, CoreVisualState.Speaking)]
    [InlineData(OrbState.WaitingApproval, CoreVisualState.WaitingApproval)]
    [InlineData(OrbState.Error, CoreVisualState.Error)]
    [InlineData(OrbState.Offline, CoreVisualState.Offline)]
    public void Every_runtime_orb_state_maps_to_exactly_one_core_visual_state(OrbState orb, CoreVisualState expected) =>
        Assert.Equal(expected, CoreVisualStates.Map(orb));

    [Fact]
    public void The_core_visual_state_follows_the_runtime_and_only_one_indicator_is_ever_lit()
    {
        var rig = new CcRig();
        rig.Core.SetOnline(true);
        Assert.Equal(CoreVisualState.Idle, rig.Center.CoreVisualState);
        Assert.True(rig.Center.CoreIsIdle);

        rig.Core.SetVoice(CcRig.Voice("Listening"));
        Assert.Equal(CoreVisualState.Listening, rig.Center.CoreVisualState);
        Assert.Equal("LISTEN", rig.Center.CoreStateLabel);
        Assert.True(rig.Center.CoreIsListening);
        Assert.False(rig.Center.CoreIsIdle);

        rig.Core.SetVoice(CcRig.Voice("Speaking"));
        Assert.Equal(CoreVisualState.Speaking, rig.Center.CoreVisualState);

        rig.Approvals.Raise("a1", "Move 4 old installers to the Recycle Bin?");
        Assert.Equal(CoreVisualState.WaitingApproval, rig.Center.CoreVisualState);
        Assert.Contains("APPROVAL REQUIRED", rig.Center.CoreStateCaption);
        Assert.True(rig.Center.CoreIsApproval);
        Assert.False(rig.Center.CoreIsSpeaking);

        rig.Core.SetOnline(false);
        Assert.Equal(CoreVisualState.Offline, rig.Center.CoreVisualState);
        Assert.Contains("OFFLINE", rig.Center.CoreStateCaption);

        var lit = new[]
        {
            rig.Center.CoreIsIdle, rig.Center.CoreIsListening, rig.Center.CoreIsThinking, rig.Center.CoreIsExecuting,
            rig.Center.CoreIsSpeaking, rig.Center.CoreIsApproval, rig.Center.CoreIsError, rig.Center.CoreIsOffline,
        };
        Assert.Single(lit, true);
    }

    [Fact]
    public void A_preview_state_overrides_the_core_only_until_it_is_cleared()
    {
        var rig = new CcRig();
        rig.Core.SetOnline(true);

        rig.Center.PreviewState = CoreVisualState.Error;
        Assert.Equal(CoreVisualState.Error, rig.Center.CoreVisualState);
        Assert.True(rig.Center.CoreIsError);

        rig.Center.PreviewState = null;
        Assert.Equal(CoreVisualState.Idle, rig.Center.CoreVisualState);
    }

    [Fact]
    public void Personal_context_is_a_compact_reading_of_the_personal_agent_and_memory()
    {
        var rig = new CcRig(agent: true, memory: true);
        rig.Memory.Rows = [new MemoryRow(MemoryCategory.Preferences, "language", "Prefers Arabic")];
        rig.Memory.Fire();
        rig.Agent.Snapshot = new AgentSnapshotDto(
            "OMI UI",
            [new AgentItemDto(1, "OMI UI", "active", true)],
            [new AgentItemDto(1, "Ship v1", "this week", false)],
            [new AgentItemDto(1, "Reply to Sam", "3 days", true), new AgentItemDto(2, "Book dentist", "1 day", false)],
            [new AgentItemDto(1, "Dentist", "tomorrow", false)],
            "Brief");
        rig.Agent.Fire();

        var lines = rig.Center.Context.ToDictionary(l => l.Label, l => l.Value);
        Assert.Equal("OMI UI", lines["Focus"]);
        Assert.Contains("Dentist", lines["Next"]);
        Assert.Contains("Ship v1", lines["Goal"]);
        Assert.Equal("2", lines["Open loops"]);
        Assert.Equal("Prefers Arabic", lines["You"]);
        Assert.Equal(2, rig.Center.OpenLoopCount);
    }

    [Fact]
    public void Memory_search_filters_by_label_or_value_without_changing_the_memory()
    {
        var rig = new CcRig(memory: true);
        rig.Memory.Rows =
        [
            new MemoryRow(MemoryCategory.Preferences, "language", "Prefers Arabic"),
            new MemoryRow(MemoryCategory.Projects, "main", "OMI assistant"),
        ];
        rig.Memory.Fire();
        Assert.Equal(2, rig.Center.FilteredMemory.Count);

        rig.Center.MemoryQuery = "omi";

        var group = Assert.Single(rig.Center.FilteredMemory);
        Assert.Contains("OMI", Assert.Single(group.Items).Value);
        Assert.Equal(2, rig.Core.MemoryGroups.Count);
    }

    [Fact]
    public void The_rail_switches_modules_by_name_and_ignores_unknown_names()
    {
        var rig = new CcRig();

        rig.Center.SelectCommand.Execute("Memory");
        Assert.True(rig.Center.IsMemory);
        Assert.False(rig.Center.IsHome);

        rig.Center.SelectCommand.Execute(CommandModule.System);
        Assert.True(rig.Center.IsSystem);

        rig.Center.SelectCommand.Execute("Nonsense");
        Assert.True(rig.Center.IsSystem);

        rig.Center.SelectCommand.Execute("Home");
        Assert.True(rig.Center.IsHome);
    }
}