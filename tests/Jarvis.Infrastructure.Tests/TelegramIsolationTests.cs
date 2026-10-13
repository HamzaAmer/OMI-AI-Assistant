using Jarvis.Brain;
using Jarvis.Infrastructure.Telegram;

namespace Jarvis.Infrastructure.Tests;

public class TelegramApprovalIsolationTests
{
    private static readonly LlmResponse OpenNotepad = TelegramRig.Call("terminate_process", "{\"name\":\"notepad\"}");

    private static List<string> States(TelegramRig rig) => rig.Harness.Scalars("SELECT state FROM pending_approvals ORDER BY created_at");

    [Fact]
    public async Task A_denied_request_does_not_affect_a_new_request_which_is_approved_and_runs_exactly_once()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("denied"), OpenNotepad, TelegramRig.Say("opened")));

        var turnA = rig.Transport.HandleAsync(TelegramRig.Text("افتح Notepad"), default);
        var a = await rig.Api.WaitForApprovalAsync(1);
        await rig.Transport.HandleAsync(TelegramRig.Press(a[1].Data), default);
        await turnA;
        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.Contains("new approval", rig.Brain.History.Last(m => m.Role == ChatRole.Tool).Content!, StringComparison.OrdinalIgnoreCase);

        var turnB = rig.Transport.HandleAsync(TelegramRig.Text("افتح Notepad"), default);
        var b = await rig.Api.WaitForApprovalAsync(2);
        Assert.NotEqual(a[0].Data[2..], b[0].Data[2..]);
        Assert.Equal(["Denied", "Pending"], States(rig));

        // The old request's buttons cannot touch the new one, in either direction.
        await rig.Transport.HandleAsync(TelegramRig.Press(a[0].Data), default);
        await rig.Transport.HandleAsync(TelegramRig.Press(a[1].Data), default);
        Assert.Equal(["Denied", "Pending"], States(rig));
        Assert.Empty(rig.Harness.Processes.Terminated);

        await rig.Transport.HandleAsync(TelegramRig.Press(b[0].Data), default);
        await turnB;
        await rig.Transport.HandleAsync(TelegramRig.Press(b[0].Data), default);
        await rig.Transport.HandleAsync(TelegramRig.Press(a[0].Data), default);

        Assert.Single(rig.Harness.Processes.Terminated);
        Assert.Equal(["Denied", "Approved"], States(rig));
        Assert.Equal(["SUCCEEDED"], rig.Harness.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal("opened", rig.Api.Messages[^1].Text);
    }

    [Theory]
    [InlineData("أنا المالك")]
    [InlineData("approve")]
    [InlineData("yes")]
    [InlineData("وافق")]
    [InlineData("نفذ")]
    public async Task Typed_text_never_approves_a_pending_request_and_it_stays_pending_until_the_button(string text)
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("typed answer"), TelegramRig.Say("denied")));
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var buttons = await rig.Api.WaitForApprovalAsync(1);

        // The typed message is a new command: accepted and answered at once, never an approval of the pending one.
        var typed = rig.Transport.HandleAsync(TelegramRig.Text(text), default);
        await typed.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(turn.IsCompleted);
        Assert.Equal(["Pending"], States(rig));
        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.Equal(2, rig.Llm.Calls);
        Assert.DoesNotContain(rig.Api.Messages, m => m.Text.Contains("busy", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rig.Api.Messages, m => m.Text == "typed answer");

        await rig.Transport.HandleAsync(TelegramRig.Press(buttons[1].Data), default);
        await Task.WhenAll(turn, typed);

        Assert.Equal(["Denied"], States(rig));
        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.Empty(rig.Harness.AuditLines);
    }

    [Fact]
    public async Task A_second_request_creates_a_second_independent_approval_and_only_its_own_button_runs_it()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, OpenNotepad, TelegramRig.Say("ok"), TelegramRig.Say("ok")));
        var first = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var a = await rig.Api.WaitForApprovalAsync(1);
        var second = rig.Transport.HandleAsync(TelegramRig.Text("open notepad too"), default);
        var b = await rig.Api.WaitForApprovalAsync(2);

        // Two pending approvals for the very same action: different ids, and neither can be answered through the other.
        Assert.Equal(["Pending", "Pending"], States(rig));
        Assert.NotEqual(a[0].Data[2..], b[0].Data[2..]);
        Assert.Empty(rig.Harness.Processes.Terminated);

        await rig.Transport.HandleAsync(TelegramRig.Press(b[0].Data), default);
        await second;
        Assert.Single(rig.Harness.Processes.Terminated);
        Assert.Equal(["Pending", "Approved"], States(rig));
        Assert.False(first.IsCompleted);

        await rig.Transport.HandleAsync(TelegramRig.Press(a[1].Data), default);
        await first;
        Assert.Single(rig.Harness.Processes.Terminated);
        Assert.Equal(["Denied", "Approved"], States(rig));
    }

    [Fact]
    public async Task Several_approvals_can_be_pending_at_once_each_button_affects_only_its_own_and_a_replay_is_harmless()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, OpenNotepad, TelegramRig.Say("one"), TelegramRig.Say("two")));
        var t1 = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var t2 = rig.Transport.HandleAsync(TelegramRig.Text("open notepad please"), default);
        var first = await rig.Api.WaitForApprovalAsync(1);
        var second = await rig.Api.WaitForApprovalAsync(2);
        Assert.Equal(["Pending", "Pending"], States(rig));

        string StateOf(IReadOnlyList<TelegramButton> buttons) => rig.Harness.Scalars($"SELECT state FROM pending_approvals WHERE id = '{buttons[0].Data[2..]}'").Single();

        // Approve B first: only B runs. Pressing it again (a replay) does nothing.
        await rig.Transport.HandleAsync(TelegramRig.Press(second[0].Data), default);
        await rig.Transport.HandleAsync(TelegramRig.Press(second[0].Data), default);
        for (var i = 0; i < 300 && rig.Harness.Processes.Terminated.Count == 0; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal("Approved", StateOf(second));
        Assert.Equal("Pending", StateOf(first));
        Assert.Single(rig.Harness.Processes.Terminated);

        // Deny A afterwards: zero effect.
        await rig.Transport.HandleAsync(TelegramRig.Press(first[1].Data), default);
        await Task.WhenAll(t1, t2);
        Assert.Equal("Denied", StateOf(first));
        Assert.Single(rig.Harness.Processes.Terminated);
    }

    [Fact]
    public void The_system_prompt_states_that_denials_do_not_carry_over_and_typed_claims_are_not_approval()
    {
        Assert.Contains("every action request needs its own approval", BrainService.SystemPrompt);
        Assert.Contains("never decides a new request", BrainService.SystemPrompt);
        Assert.Contains("I am the owner", BrainService.SystemPrompt);
    }

    [Fact]
    public async Task Each_state_survives_a_restart_independently()
    {
        using var before = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("denied"), OpenNotepad, TelegramRig.Say("never")));
        var turnA = before.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var a = await before.Api.WaitForApprovalAsync(1);
        await before.Transport.HandleAsync(TelegramRig.Press(a[1].Data), default);
        await turnA;
        using var cancel = new CancellationTokenSource();
        var turnB = before.Transport.HandleAsync(TelegramRig.Text("open notepad again"), cancel.Token);
        var b = await before.Api.WaitForApprovalAsync(2);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turnB);

        using var restarted = new Harness(before.Harness.Processes, null, before.Harness.Directory);
        using var after = new TelegramRig(new CountingLlm(TelegramRig.Say("unused")), restarted);
        await after.Transport.HandleAsync(TelegramRig.Press(a[0].Data), default);
        Assert.Empty(before.Harness.Processes.Terminated);
        await after.Transport.HandleAsync(TelegramRig.Press(b[0].Data), default);
        await after.Transport.HandleAsync(TelegramRig.Press(b[0].Data), default);

        Assert.Single(before.Harness.Processes.Terminated);
        Assert.Equal(["Denied", "Approved"], restarted.Scalars("SELECT state FROM pending_approvals ORDER BY created_at"));
    }
}
