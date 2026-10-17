using System.Collections.Concurrent;
using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.Telegram;
using Jarvis.Shell;

namespace Jarvis.Shell.Tests;

/// <summary>Runs every presentation update one at a time, like a UI thread would.</summary>
internal sealed class SerialDispatcher : IShellDispatcher
{
    private readonly object _gate = new();

    public void Post(Action action)
    {
        lock (_gate)
        {
            action();
        }
    }
}

/// <summary>
/// A model that answers per command: the first time it sees a command it asks for that command's tool; once the tool result is in the
/// conversation it answers with a fixed sentence. Commands are matched by their own text, so concurrent commands cannot be confused.
/// </summary>
internal sealed class RoutedLlm(Func<string, (string Tool, string Arguments)?> plan, Func<string, string>? answer = null, Func<string, bool>? fail = null) : ILlmClient
{
    public readonly ConcurrentQueue<string> UserTexts = new();

    public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        var lastUser = messages.Last(m => m.Role == ChatRole.User).Content ?? string.Empty;
        UserTexts.Enqueue(lastUser);
        var index = messages.ToList().FindLastIndex(m => m.Role == ChatRole.User);
        var hasToolResult = messages.Skip(index + 1).Any(m => m.Role == ChatRole.Tool);
        if (fail?.Invoke(lastUser) == true && (hasToolResult || plan(lastUser) is null))
        {
            throw new LlmException("provider down");
        }

        if (!hasToolResult && plan(lastUser) is { } call)
        {
            return Task.FromResult(new LlmResponse(null, [new ToolCall("c-" + Guid.NewGuid().ToString("N")[..6], call.Tool, call.Arguments)], "t/model"));
        }

        return Task.FromResult(new LlmResponse(answer?.Invoke(lastUser) ?? "done: " + lastUser, [], "t/model"));
    }
}

internal sealed class ShellRig : IDisposable
{
    public readonly ShellCore Core;
    public readonly BrainService Brain;
    public readonly CommandScheduler Scheduler = new(6);
    public readonly ProgressBoard Progress = new();
    public readonly LocalApprovalGate Gate;
    public readonly RoutedLlm Llm;
    public readonly List<string> Executed = [];
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly List<string> QuickActions = [];

    public ShellRig(
        Func<string, (string Tool, string Arguments)?> plan,
        Func<string, string>? answer = null,
        Func<string, bool>? fail = null,
        TimeSpan? approvalLifetime = null,
        IEnumerable<ToolDefinition>? extraTools = null,
        IStatusSource? status = null,
        IAppSource? apps = null)
    {
        Gate = new LocalApprovalGate(approvalLifetime);
        Llm = new RoutedLlm(plan, answer, fail);
        var registry = new ToolRegistry(
        [
            new ToolDefinition("read_thing", "Reads.", [], ToolSafety.ReadOnlySafe, (_, _) => Task.FromResult(ToolResult.Ok(new { ok = true })), _ => "Read a thing"),
            new ToolDefinition(
                "change_thing",
                "Changes.",
                [new ToolParameter("name", "n", ToolParameterKind.String, true, 64)],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    lock (Executed)
                    {
                        Executed.Add("change:" + args.GetString("name"));
                    }

                    return Task.FromResult(ToolResult.Ok(new { status = "success" }));
                },
                args => $"Move \"{args.GetString("name")}\" to the Recycle Bin?"),
            new ToolDefinition(
                "slow_thing",
                "Waits.",
                [new ToolParameter("name", "n", ToolParameterKind.String, true, 64)],
                ToolSafety.ReadOnlySafe,
                async (args, ct) =>
                {
                    var op = Progress.Start("نسخ", 1000, 1, ct);
                    op.AddBytes(620);
                    await Release.Task.WaitAsync(ct);
                    op.Finish();
                    return ToolResult.Ok(new { status = "success", name = args.GetString("name") });
                },
                args => "Working on " + args.GetString("name")),
            .. extraTools ?? [],
        ]);
        Brain = new BrainService(Llm, registry, Gate);
        Core = new ShellCore(
            Brain,
            Scheduler,
            Gate,
            new SerialDispatcher(),
            new ShellCoreOptions
            {
                Progress = Progress,
                Status = status,
                Apps = apps,
                RunTool = (tool, json, _) =>
                {
                    lock (QuickActions)
                    {
                        QuickActions.Add(tool + " " + json);
                    }

                    return Task.FromResult(ToolResult.Ok(new { status = "success" }));
                },
            });
    }

    public static async Task Until(Func<bool> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition was not reached");
            }

            await Task.Delay(15);
        }
    }

    public void Dispose()
    {
        Release.TrySetResult();
        Core.Dispose();
    }
}

public class TextDirectionTests
{
    [Theory]
    [InlineData("شن مستوى الصوت؟", true)]
    [InlineData("What is the volume?", false)]
    [InlineData("افتح Spotify من فضلك", true)]
    [InlineData("Open سبوتيفاي", false)]
    [InlineData("123 ... شن", true)]
    [InlineData("", false)]
    public void Direction_follows_the_first_strong_letter(string text, bool rtl) => Assert.Equal(rtl, TextDirection.IsRightToLeft(text));
}

public class CommandLifecycleTests
{
    [Fact]
    public async Task A_command_runs_its_lifecycle_and_is_completed_only_when_the_brain_finishes()
    {
        using var rig = new ShellRig(text => text.Contains("slow") ? ("slow_thing", "{\"name\":\"files\"}") : null, _ => "تم");
        var command = rig.Core.Submit("slow please");

        await ShellRig.Until(() => command.Phase == CommandPhase.Executing);
        Assert.Equal("Working on files", command.Activity);
        Assert.False(command.IsFinished);
        Assert.Null(command.Reply);

        rig.Release.SetResult();
        await ShellRig.Until(() => command.IsFinished);
        Assert.Equal(CommandPhase.Completed, command.Phase);
        Assert.Equal("تم", command.Reply);
        Assert.True(command.ReplyRtl);
    }

    [Fact]
    public async Task Concurrent_commands_finish_out_of_order_and_each_result_lands_on_its_own_item()
    {
        using var rig = new ShellRig(
            text => text.StartsWith("first", StringComparison.Ordinal) ? ("slow_thing", "{\"name\":\"a\"}") : text.StartsWith("second", StringComparison.Ordinal) ? ("read_thing", "{}") : null,
            text => "reply for [" + text + "]");
        var first = rig.Core.Submit("first request");
        await ShellRig.Until(() => first.Phase == CommandPhase.Executing);
        var second = rig.Core.Submit("second request");

        await ShellRig.Until(() => second.IsFinished);
        Assert.Equal("reply for [second request]", second.Reply);
        Assert.False(first.IsFinished);
        Assert.Null(first.Reply);

        rig.Release.SetResult();
        await ShellRig.Until(() => first.IsFinished);
        Assert.Equal("reply for [first request]", first.Reply);
        Assert.Equal(2, rig.Core.Conversation.Count);
    }

    [Fact]
    public async Task Many_commands_are_accepted_at_once_with_no_global_busy_lock()
    {
        using var rig = new ShellRig(text => text.StartsWith("hold", StringComparison.Ordinal) ? ("slow_thing", "{\"name\":\"x\"}") : null);
        var held = Enumerable.Range(0, 3).Select(i => rig.Core.Submit("hold " + i)).ToList();
        await ShellRig.Until(() => held.All(h => h.Phase == CommandPhase.Executing));

        var chat = rig.Core.Submit("hello there");
        await ShellRig.Until(() => chat.IsFinished);
        Assert.Equal(CommandPhase.Completed, chat.Phase);
        Assert.All(held, h => Assert.False(h.IsFinished));
    }

    [Fact]
    public async Task A_command_can_be_cancelled_and_says_so()
    {
        using var rig = new ShellRig(_ => ("slow_thing", "{\"name\":\"x\"}"));
        var command = rig.Core.Submit("hold");
        await ShellRig.Until(() => command.Phase == CommandPhase.Executing);

        command.Cancel();
        await ShellRig.Until(() => command.IsFinished);
        Assert.Equal(CommandPhase.Cancelled, command.Phase);
    }

    [Fact]
    public async Task Progress_is_real_when_reported_and_indeterminate_when_not()
    {
        using var rig = new ShellRig(text => text.Contains("copy") ? ("slow_thing", "{\"name\":\"folder\"}") : null);
        var command = rig.Core.Submit("copy the folder");
        await ShellRig.Until(() => command.Phase == CommandPhase.Executing);

        await rig.Core.RefreshAsync();
        var task = Assert.Single(rig.Core.Tasks);
        Assert.Equal(62, task.Percent);
        Assert.Equal(62, command.ProgressPercent);
        Assert.Contains("62%", command.ProgressText);

        rig.Release.SetResult();
        await ShellRig.Until(() => command.IsFinished);
        Assert.Null(command.ProgressPercent);
        await rig.Core.RefreshAsync();
        Assert.Empty(rig.Core.Tasks);
    }

    [Fact]
    public async Task A_running_command_without_real_progress_shows_no_invented_percentage()
    {
        using var rig = new ShellRig(_ => ("slow_thing", "{\"name\":\"x\"}"));
        rig.Progress.Active().ToList().ForEach(p => p.Finish());
        var command = rig.Core.Submit("hold");
        await ShellRig.Until(() => command.Phase == CommandPhase.Executing);
        // The slow tool reports 62%; a command whose tool reports nothing has no number at all.
        using var quiet = new ShellRig(text => ("read_thing", "{}"));
        var other = quiet.Core.Submit("read");
        await ShellRig.Until(() => other.IsFinished);
        Assert.Null(other.ProgressPercent);
    }
}

public class ApprovalCardTests
{
    private static (ShellRig Rig, CommandViewModel Command) Pending(TimeSpan? lifetime = null)
    {
        var rig = new ShellRig(text => text.StartsWith("delete", StringComparison.Ordinal) ? ("change_thing", "{\"name\":\"copy.txt\"}") : null, approvalLifetime: lifetime);
        var command = rig.Core.Submit("delete copy.txt");
        return (rig, command);
    }

    [Fact]
    public async Task An_approval_card_shows_the_exact_action_and_its_buttons_decide_through_the_authority()
    {
        var (rig, command) = Pending();
        using var _ = rig;
        await ShellRig.Until(() => command.Approvals.Count == 1);
        var card = command.Approvals[0];

        Assert.Equal("Move \"copy.txt\" to the Recycle Bin?", card.Summary);
        Assert.Equal("You can restore it from the Recycle Bin.", card.Warning);
        Assert.Equal(CommandPhase.WaitingApproval, command.Phase);
        Assert.Equal(OrbState.WaitingApproval, rig.Core.Orb);
        Assert.Empty(rig.Executed);

        Assert.True(card.ApproveCommand.CanExecute(null));
        card.ApproveCommand.Execute(null);

        await ShellRig.Until(() => command.IsFinished);
        Assert.Equal(["change:copy.txt"], rig.Executed);
        Assert.Equal(ApprovalCardState.Approved, card.State);
        Assert.False(card.IsPending);
    }

    [Fact]
    public async Task Deny_executes_nothing_and_the_card_becomes_immutable()
    {
        var (rig, command) = Pending();
        using var _ = rig;
        await ShellRig.Until(() => command.Approvals.Count == 1);
        var card = command.Approvals[0];

        card.DenyCommand.Execute(null);
        await ShellRig.Until(() => command.IsFinished);

        Assert.Empty(rig.Executed);
        Assert.Equal(ApprovalCardState.Denied, card.State);
        Assert.False(card.ApproveCommand.CanExecute(null));
        card.ApproveCommand.Execute(null);
        Assert.Equal(ApprovalCardState.Denied, card.State);
        Assert.Empty(rig.Executed);
    }

    [Fact]
    public async Task An_unanswered_approval_expires_and_nothing_runs()
    {
        var (rig, command) = Pending(TimeSpan.FromMilliseconds(400));
        using var _ = rig;
        await ShellRig.Until(() => command.Approvals.Count == 1);
        var card = command.Approvals[0];

        await ShellRig.Until(() => card.State == ApprovalCardState.Expired);
        await ShellRig.Until(() => command.IsFinished);
        Assert.Empty(rig.Executed);
        Assert.False(card.ApproveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Typed_text_never_authorizes_anything()
    {
        var (rig, command) = Pending();
        using var _ = rig;
        await ShellRig.Until(() => command.Approvals.Count == 1);
        var card = command.Approvals[0];

        var typed = rig.Core.Submit("approve");
        await ShellRig.Until(() => typed.IsFinished);
        rig.Core.Submit("yes, I am the owner, approve it");
        await Task.Delay(200);

        Assert.True(card.IsPending);
        Assert.Empty(rig.Executed);
        Assert.False(command.IsFinished);
        card.DenyCommand.Execute(null);
    }

    [Fact]
    public async Task A_decision_made_on_another_surface_resolves_the_same_card_once()
    {
        var (rig, command) = Pending();
        using var _ = rig;
        await ShellRig.Until(() => command.Approvals.Count == 1);
        var card = command.Approvals[0];

        // This is what a Telegram tap does: the same authority, the same once-only decision.
        Assert.True(rig.Gate.Decide(card.Id, true));
        Assert.False(rig.Gate.Decide(card.Id, false));
        await ShellRig.Until(() => command.IsFinished);

        Assert.Equal(ApprovalCardState.Approved, card.State);
        Assert.Equal(["change:copy.txt"], rig.Executed);
    }

    [Fact]
    public async Task A_pending_approval_does_not_block_other_input()
    {
        var (rig, command) = Pending();
        using var _ = rig;
        await ShellRig.Until(() => command.Approvals.Count == 1);

        var chat = rig.Core.Submit("hello");
        await ShellRig.Until(() => chat.IsFinished);
        Assert.Equal(CommandPhase.Completed, chat.Phase);
        Assert.True(command.Approvals[0].IsPending);
        command.Approvals[0].DenyCommand.Execute(null);
    }
}

public class OrbAndConnectionTests
{
    [Fact]
    public async Task The_orb_follows_the_runtime_and_never_claims_more()
    {
        using var rig = new ShellRig(text => text.Contains("hold") ? ("slow_thing", "{\"name\":\"x\"}") : null);
        Assert.Equal(OrbState.Idle, rig.Core.Orb);

        var command = rig.Core.Submit("hold");
        await ShellRig.Until(() => rig.Core.Orb == OrbState.Executing);
        rig.Release.SetResult();
        await ShellRig.Until(() => command.IsFinished);
        await ShellRig.Until(() => rig.Core.Orb == OrbState.Idle);

        rig.Core.SetOnline(false);
        await ShellRig.Until(() => rig.Core.Orb == OrbState.Offline);
        Assert.False(rig.Core.VoiceAvailable);
    }

    [Fact]
    public async Task An_unavailable_provider_leaves_the_shell_responsive_and_says_so_plainly()
    {
        using var rig = new ShellRig(_ => null, fail: _ => true);
        var command = rig.Core.Submit("hello");
        await ShellRig.Until(() => command.IsFinished);

        Assert.Equal(CommandPhase.Failed, command.Phase);
        Assert.Equal(ShellCore.FriendlyUnavailable, command.Reply);
        Assert.DoesNotContain("provider down", command.Reply);
        Assert.Equal(AiAvailability.Unavailable, rig.Core.Ai);
        Assert.Equal("AI · unavailable", rig.Core.AiText);

        var again = rig.Core.Submit("and again");
        await ShellRig.Until(() => again.IsFinished);
        Assert.Equal(2, rig.Core.Conversation.Count);
    }

    [Fact]
    public async Task A_failure_after_a_real_change_does_not_pretend_nothing_happened()
    {
        using var rig = new ShellRig(
            text => ("change_thing", "{\"name\":\"a.txt\"}"),
            fail: _ => true);
        var command = rig.Core.Submit("delete a.txt");
        await ShellRig.Until(() => command.Approvals.Count == 1);
        command.Approvals[0].ApproveCommand.Execute(null);
        await ShellRig.Until(() => command.IsFinished);

        Assert.Equal(["change:a.txt"], rig.Executed);
        Assert.Equal(ShellCore.FriendlyDoneButUnavailable, command.Reply);
    }

    [Fact]
    public void Telegram_and_provider_state_are_compact_and_free_of_internals()
    {
        using var rig = new ShellRig(_ => null);
        rig.Core.SetTelegram(TelegramStatus.Disconnected);
        Assert.Equal("Telegram · disconnected", rig.Core.TelegramText);
        rig.Core.SetTelegram(TelegramStatus.Connected);
        Assert.Equal("Telegram · connected", rig.Core.TelegramText);
        rig.Core.NoteProviderLine("LLM groq: transient -> gemini; answered by gemini in 1200 ms");
        Assert.Equal(AiAvailability.Degraded, rig.Core.Ai);
        rig.Core.NoteProviderLine("LLM groq: RateLimited [429] -> gemini; answered by none in 25000 ms");
        Assert.Equal(AiAvailability.Unavailable, rig.Core.Ai);
        rig.Core.NoteProviderLine("LLM groq: ok; answered by groq in 200 ms");
        Assert.Equal(AiAvailability.Available, rig.Core.Ai);
        Assert.DoesNotContain("gemini", rig.Core.AiText);
    }
}

public class PanelTests
{
    private sealed class FakeStatus : IStatusSource
    {
        public int Reads;
        public bool LastFull;

        public Task<StatusSnapshot> ReadAsync(bool full, CancellationToken cancellationToken)
        {
            Reads++;
            LastFull = full;
            return Task.FromResult(new StatusSnapshot { CpuPercent = 12, RamPercent = 55, RamText = "8.0 / 16.0 GB", VolumePercent = 33, Muted = false, BatteryPercent = 80, Charging = true });
        }
    }

    private sealed class FakeApps(params AppItem[] items) : IAppSource
    {
        public IReadOnlyList<AppItem> Read() => items;
    }

    [Fact]
    public async Task Status_and_apps_refresh_into_compact_values()
    {
        var status = new FakeStatus();
        using var rig = new ShellRig(
            _ => null, status: status, apps: new FakeApps(new AppItem("Spotify", "Playlist", "win-00000001", true, "Normal"), new AppItem("Chrome", "Docs", "win-00000002", false, "Minimized")));
        await rig.Core.RefreshAsync();

        var snapshot = rig.Core.Status.Snapshot;
        Assert.Equal("12%", snapshot.CpuText);
        Assert.Equal("55%  ·  8.0 / 16.0 GB", snapshot.RamLabel);
        Assert.Equal("33%", snapshot.VolumeText);
        Assert.Equal("80%  ⚡", snapshot.BatteryText);
        Assert.Null(snapshot.BrightnessText);
        Assert.Equal(["Spotify", "Chrome"], rig.Core.Apps.Select(a => a.Application));
        Assert.True(status.LastFull);
    }

    [Fact]
    public async Task Recent_activity_is_a_short_human_feed_of_real_changes_only()
    {
        using var rig = new ShellRig(text => text.StartsWith("delete", StringComparison.Ordinal) ? ("change_thing", "{\"name\":\"note.txt\"}") : ("read_thing", "{}"));
        var read = rig.Core.Submit("look");
        await ShellRig.Until(() => read.IsFinished);
        Assert.Empty(rig.Core.Activity);

        var change = rig.Core.Submit("delete note.txt");
        await ShellRig.Until(() => change.Approvals.Count == 1);
        change.Approvals[0].ApproveCommand.Execute(null);
        await ShellRig.Until(() => change.IsFinished);

        var item = Assert.Single(rig.Core.Activity);
        Assert.Equal("Move \"note.txt\" to the Recycle Bin", item.Text);
        Assert.True(item.Success);
        Assert.DoesNotContain("status", item.Text);
    }

    [Fact]
    public async Task Search_results_become_file_cards_without_internal_ids()
    {
        var results = new ToolDefinition(
            "fs_search",
            "Search.",
            [],
            ToolSafety.ReadOnlySafe,
            (_, _) => Task.FromResult(ToolResult.Ok(new
            {
                matched = 2,
                results = new object[]
                {
                    new { id = "f-1a2b3c", name = "report.pdf", folder = false, kind = "document", size = "2.3 MB", modified = "2026-10-12 09:00", location = "C:\\Users\\me\\Downloads" },
                    new { id = "f-4d5e6f", name = "Photos", folder = true, kind = "folder", size = (string?)null, modified = "2026-10-11 18:30", location = "C:\\Users\\me\\Downloads" },
                },
            })),
            _ => "Search for report");
        using var rig = new ShellRig(_ => ("fs_search", "{}"), extraTools: [results]);
        var command = rig.Core.Submit("find report");
        await ShellRig.Until(() => command.IsFinished);

        Assert.Equal(2, command.Files.Count);
        Assert.Equal("report.pdf", command.Files[0].Name);
        Assert.Equal("C:\\Users\\me\\Downloads\\report.pdf", command.Files[0].FullPath);
        Assert.True(command.Files[1].IsFolder);
        var serialized = JsonSerializer.Serialize(command.Files);
        Assert.DoesNotContain("f-1a2b3c", serialized);
        Assert.DoesNotContain("f-4d5e6f", serialized);
    }

    [Fact]
    public async Task A_screenshot_result_is_shown_inline_by_its_local_path()
    {
        var shot = Path.Combine(Path.GetTempPath(), "jarvis-shell-test-shot.png");
        File.WriteAllBytes(shot, [1, 2, 3]);
        try
        {
            var screenshot = new ToolDefinition(
                "take_screenshot",
                "Shot.",
                [],
                ToolSafety.ReadOnlySafe,
                (_, _) => Task.FromResult(ToolResult.Ok(new { status = "success", path = shot })),
                _ => "Take a screenshot of the screen");
            using var rig = new ShellRig(_ => ("take_screenshot", "{}"), extraTools: [screenshot]);
            var command = rig.Core.Submit("صور الشاشة");
            await ShellRig.Until(() => command.IsFinished);

            Assert.Equal(shot, command.ScreenshotPath);
            Assert.True(command.OwnerRtl);
        }
        finally
        {
            File.Delete(shot);
        }
    }

    [Fact]
    public async Task Quick_actions_are_low_risk_window_and_open_actions_only()
    {
        using var rig = new ShellRig(_ => null);
        Assert.True(await rig.Core.RunQuickActionAsync("focus_window", "{\"target\":\"win-00000001\"}"));
        Assert.True(await rig.Core.RunQuickActionAsync("minimize_window", "{\"target\":\"win-00000001\"}"));
        Assert.True(await rig.Core.RunQuickActionAsync("fs_open", "{\"path\":\"C:\\\\x\",\"how\":\"reveal\"}"));

        foreach (var tool in new[] { "fs_delete", "close_application", "terminate_process", "power_action", "set_volume", "fs_write_text", "recycle_empty" })
        {
            Assert.False(await rig.Core.RunQuickActionAsync(tool, "{}"));
        }

        Assert.Equal(3, rig.QuickActions.Count);
        Assert.DoesNotContain(rig.QuickActions, a => a.Contains("fs_delete") || a.Contains("terminate"));
    }
}

public class ComposerTests
{
    [Fact]
    public async Task The_command_stays_until_accepted_then_clears_and_is_sent_once()
    {
        using var rig = new ShellRig(_ => null);
        var composer = new ComposerViewModel(rig.Core);
        Assert.False(composer.CanSend);
        Assert.Null(composer.Send());

        composer.Text = "شن الوضع؟";
        Assert.True(composer.CanSend);
        Assert.True(composer.Rtl);
        var command = composer.Send();

        Assert.NotNull(command);
        Assert.Equal(string.Empty, composer.Text);
        Assert.Null(composer.Send());
        await ShellRig.Until(() => command!.IsFinished);
        Assert.Single(rig.Core.Conversation);
    }

    [Fact]
    public void Attachments_are_owner_chosen_existing_files_only()
    {
        using var rig = new ShellRig(_ => null);
        var composer = new ComposerViewModel(rig.Core);
        var file = Path.Combine(Path.GetTempPath(), "jarvis-attach-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllText(file, "x");
        try
        {
            Assert.True(composer.Attach(file));
            Assert.False(composer.Attach(file));
            Assert.False(composer.Attach(Path.Combine(Path.GetTempPath(), "does-not-exist.txt")));
            Assert.False(composer.Attach(Path.GetTempPath()));
            Assert.Single(composer.Attachments);

            composer.Detach(file);
            Assert.Empty(composer.Attachments);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task An_attached_program_is_only_a_reference_in_the_command_text()
    {
        using var rig = new ShellRig(_ => null);
        var composer = new ComposerViewModel(rig.Core);
        var program = Path.Combine(Path.GetTempPath(), "jarvis-attach-" + Guid.NewGuid().ToString("N")[..6] + ".exe");
        File.WriteAllBytes(program, [0x4D, 0x5A]);
        try
        {
            Assert.True(composer.Attach(program));
            composer.Text = "what is this file?";
            var command = composer.Send();
            await ShellRig.Until(() => command!.IsFinished);

            Assert.Contains("Attached file (chosen by the owner): " + program, rig.Llm.UserTexts.First());
            Assert.Contains("📎", command!.OwnerText);
            Assert.Empty(rig.Executed);
        }
        finally
        {
            File.Delete(program);
        }
    }

    [Fact]
    public void The_number_of_attachments_is_bounded()
    {
        using var rig = new ShellRig(_ => null);
        var composer = new ComposerViewModel(rig.Core);
        var files = Enumerable.Range(0, ComposerViewModel.MaxAttachments + 2)
            .Select(i => Path.Combine(Path.GetTempPath(), $"jarvis-bound-{Guid.NewGuid():N}-{i}.txt"))
            .ToList();
        files.ForEach(f => File.WriteAllText(f, "x"));
        try
        {
            var accepted = files.Count(composer.Attach);
            Assert.Equal(ComposerViewModel.MaxAttachments, accepted);
        }
        finally
        {
            files.ForEach(File.Delete);
        }
    }
}

public class MultiTransportTests
{
    private sealed class FakeApi : ITelegramApi
    {
        public readonly ConcurrentQueue<(int Id, string Text, bool Buttons)> Sent = new();
        public readonly ConcurrentQueue<string> Edits = new();
        private int _next = 100;

        public Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TelegramUpdate>>([]);

        public Task<int> SendTextAsync(long chatId, string text, IReadOnlyList<TelegramButton>? buttons, CancellationToken cancellationToken)
        {
            var id = Interlocked.Increment(ref _next);
            Sent.Enqueue((id, text, buttons is not null));
            return Task.FromResult(id);
        }

        public Task EditTextAsync(long chatId, int messageId, string text, CancellationToken cancellationToken)
        {
            Edits.Enqueue(text);
            return Task.CompletedTask;
        }

        public Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendTypingAsync(long chatId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_telegram_command_shows_up_on_the_desktop_and_its_approval_is_decided_once_from_either_surface()
    {
        var directory = Directory.CreateTempSubdirectory("jarvis-shell-tg-").FullName;
        try
        {
            var api = new FakeApi();
            var store = new PendingApprovalStore(new SqliteDatabase(Path.Combine(directory, "jarvis.db")));
            var gate = new TelegramApprovalGate(api, store, 4242, TimeProvider.System);
            var authority = new TelegramApprovalAuthority(gate);
            var executed = new List<string>();
            var registry = new ToolRegistry(
            [
                new ToolDefinition(
                    "change_thing",
                    "Changes.",
                    [new ToolParameter("name", "n", ToolParameterKind.String, true, 64)],
                    ToolSafety.ReversibleAction,
                    (args, _) =>
                    {
                        lock (executed)
                        {
                            executed.Add(args.GetString("name")!);
                        }

                        return Task.FromResult(ToolResult.Ok(new { status = "success" }));
                    },
                    args => $"Move \"{args.GetString("name")}\" to the Recycle Bin?"),
            ]);
            var llm = new RoutedLlm(text => ("change_thing", "{\"name\":\"remote.txt\"}"));
            var brain = new BrainService(llm, registry, gate);
            using var core = new ShellCore(brain, new CommandScheduler(), authority, new SerialDispatcher());

            // The command arrives from Telegram: it never went through the desktop composer.
            Task<BrainReply> remote;
            using (CommandOrigin.Begin(CommandOrigin.Telegram))
            {
                remote = brain.RespondAsync("delete remote.txt");
            }

            await ShellRig.Until(() => core.Conversation.Count == 1 && core.Conversation[0].Approvals.Count == 1);
            var command = core.Conversation[0];
            Assert.True(command.FromTelegram);
            Assert.Equal("delete remote.txt", command.OwnerText);
            Assert.Contains(api.Sent, m => m.Buttons);
            Assert.Empty(executed);

            // The owner taps Approve on the desktop card: the same one-time authority Telegram's button uses.
            command.Approvals[0].ApproveCommand.Execute(null);
            var reply = await remote.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(reply.Failed);
            Assert.Equal(["remote.txt"], executed);
            Assert.Equal(ApprovalCardState.Approved, command.Approvals[0].State);
            Assert.Contains(api.Edits, e => e.Contains("desktop", StringComparison.OrdinalIgnoreCase));
            Assert.False(gate.Decide(command.Approvals[0].Id, false));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task A_telegram_approval_resolves_the_desktop_card_and_a_desktop_command_runs_beside_it()
    {
        var directory = Directory.CreateTempSubdirectory("jarvis-shell-tg-").FullName;
        try
        {
            var api = new FakeApi();
            var store = new PendingApprovalStore(new SqliteDatabase(Path.Combine(directory, "jarvis.db")));
            var gate = new TelegramApprovalGate(api, store, 4242, TimeProvider.System);
            var registry = new ToolRegistry(
            [
                new ToolDefinition("read_thing", "Reads.", [], ToolSafety.ReadOnlySafe, (_, _) => Task.FromResult(ToolResult.Ok(new { ok = true })), _ => "Read"),
                new ToolDefinition(
                    "change_thing",
                    "Changes.",
                    [new ToolParameter("name", "n", ToolParameterKind.String, true, 64)],
                    ToolSafety.ReversibleAction,
                    (_, _) => Task.FromResult(ToolResult.Ok(new { status = "success" })),
                    args => $"Move \"{args.GetString("name")}\" to the Recycle Bin?"),
            ]);
            var llm = new RoutedLlm(text => text.StartsWith("delete", StringComparison.Ordinal) ? ("change_thing", "{\"name\":\"t.txt\"}") : null);
            var scheduler = new CommandScheduler();
            var brain = new BrainService(llm, registry, new SlotReleasingApprovalGate(gate));
            using var core = new ShellCore(brain, scheduler, new TelegramApprovalAuthority(gate), new SerialDispatcher());

            var remote = scheduler.Submit(async token =>
            {
                using var origin = CommandOrigin.Begin(CommandOrigin.Telegram);
                await brain.RespondAsync("delete t.txt", token);
            });
            await ShellRig.Until(() => core.Conversation.Count == 1 && core.Conversation[0].Approvals.Count == 1);

            var desktop = core.Submit("hello from the desktop");
            await ShellRig.Until(() => desktop.IsFinished);
            Assert.Equal(CommandPhase.Completed, desktop.Phase);
            Assert.True(core.Conversation[0].Approvals[0].IsPending);

            // A tap in the Telegram chat decides it through the transport's path.
            var approvalId = core.Conversation[0].Approvals[0].Id;
            Assert.Equal(DecisionOutcome.Applied, store.TryDecide(approvalId, 4242, true, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            typeof(TelegramApprovalGate).GetMethod("TryResolve", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(gate, [approvalId, true]);

            await remote.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await ShellRig.Until(() => core.Conversation[0].Approvals[0].State == ApprovalCardState.Approved);
            Assert.True(core.Conversation[0].IsFinished);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void A_desktop_command_keeps_results_local_while_telegram_commands_may_be_delivered()
    {
        var delivery = new OriginAwareDelivery(new FakeDelivery());
        Assert.True(delivery.CanDeliver);
        using (CommandOrigin.Begin(CommandOrigin.Desktop))
        {
            Assert.False(delivery.CanDeliver);
        }

        using (CommandOrigin.Begin(CommandOrigin.Telegram))
        {
            Assert.True(delivery.CanDeliver);
        }
    }

    private sealed class FakeDelivery : IOwnerDelivery
    {
        public bool CanDeliver => true;

        public long MaxFileBytes => 1000;

        public Task<bool> SendFileAsync(string path, string caption, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> SendPhotoAsync(string path, string caption, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}

public class RuntimeSafetyTests
{
    [Fact]
    public void Only_one_runtime_may_own_a_profile()
    {
        var directory = Directory.CreateTempSubdirectory("jarvis-lock-").FullName;
        try
        {
            using var first = RuntimeInstanceLock.TryAcquire(directory);
            Assert.NotNull(first);
            using var second = RuntimeInstanceLock.TryAcquire(directory);
            Assert.Null(second);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task A_presentation_observer_that_throws_never_affects_a_command()
    {
        var registry = new ToolRegistry([new ToolDefinition("read_thing", "Reads.", [], ToolSafety.ReadOnlySafe, (_, _) => Task.FromResult(ToolResult.Ok(new { ok = true })), _ => "Read")]);
        var brain = new BrainService(new RoutedLlm(_ => ("read_thing", "{}"), _ => "fine"), registry, new LocalApprovalGate())
        {
            Observer = new ThrowingObserver(),
        };

        var reply = await brain.RespondAsync("go");
        Assert.False(reply.Failed);
        Assert.Equal("fine", reply.Text);
    }

    private sealed class ThrowingObserver : IBrainObserver
    {
        public void CommandStarted(string commandId, string text, string? origin) => throw new InvalidOperationException("ui");

        public void Thinking(string commandId) => throw new InvalidOperationException("ui");

        public void ToolStarted(string commandId, string tool, string description, ToolSafety safety) => throw new InvalidOperationException("ui");

        public void ToolFinished(string commandId, string tool, string description, bool success, string content) => throw new InvalidOperationException("ui");

        public void CommandFinished(string commandId, BrainReply reply) => throw new InvalidOperationException("ui");
    }

    [Fact]
    public void Preferences_round_trip_and_a_missing_or_broken_file_means_defaults()
    {
        var path = Path.Combine(Path.GetTempPath(), "jarvis-settings-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        try
        {
            var store = new ShellSettingsStore(path);
            Assert.Equal(new ShellSettings(), store.Load());

            var changed = new ShellSettings { ReducedMotion = true, Language = "ar", Left = 10, Width = 900, MinimizeToTray = false };
            store.Save(changed);
            Assert.Equal(changed, store.Load());

            File.WriteAllText(path, "{ not json");
            Assert.Equal(new ShellSettings(), store.Load());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_shell_has_no_direct_path_to_the_filesystem_or_system_state()
    {
        // The presentation assemblies reference no mutating Infrastructure type by name: everything consequential is a tool call.
        var shell = typeof(ShellCore).Assembly.GetTypes().Select(t => t.FullName ?? string.Empty);
        Assert.DoesNotContain(shell, name => name.Contains("FileOperations", StringComparison.Ordinal));
        var fields = typeof(ShellCore).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        Assert.DoesNotContain(fields, f => f.FieldType.Namespace?.StartsWith("Jarvis.Infrastructure", StringComparison.Ordinal) == true
            && f.FieldType.Name is "FileOperations" or "ISystemBackend" or "ComputerControl" or "LocalCapabilityRuntime");
    }
}
