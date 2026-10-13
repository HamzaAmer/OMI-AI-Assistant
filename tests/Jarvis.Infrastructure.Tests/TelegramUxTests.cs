using Jarvis.Brain;
using Jarvis.Infrastructure.Telegram;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

public class TelegramApprovalUxTests
{
    private const long Owner = TelegramRig.Owner;

    private static readonly LlmResponse OpenNotepad = TelegramRig.Call("terminate_process", "{\"name\":\"notepad\"}");

    private sealed class Rig : IDisposable
    {
        public readonly Harness Harness;
        public readonly FakeTelegram Api = new();
        public readonly TestTime Time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        public readonly TelegramTransport Transport;
        private readonly bool _owns;

        public Rig(CountingLlm llm, Harness? existing = null, RecordingProcesses? processes = null)
        {
            _owns = existing is null;
            Harness = existing ?? new Harness(processes ?? new RecordingProcesses(new ProcessInfo("notepad", 4242, 1, 1)));
            var store = new PendingApprovalStore(Harness.Database);
            var observed = new ObservedExecutor(Harness.Runtime.Executor);
            var registry = WindowsTools.CreateRegistry(new StatusStub(), observed, Harness.Processes, 999, Harness.Runtime.Catalog);
            var gate = new TelegramApprovalGate(Api, store, Owner, Time);
            Transport = new TelegramTransport(Api, Owner, new BrainService(llm, registry, gate), gate, store, registry, Time, TextWriter.Null);
            observed.Executed += Transport.OnExecutedAsync;
        }

        public void Dispose()
        {
            if (_owns)
            {
                Harness.Dispose();
            }
        }
    }

    private static void AssertClean(string text)
    {
        foreach (var internalWord in new[] { "{", "}", "\"", "SUCCEEDED", "task", "audit", "recorded", "persisted", "Pending", "fingerprint", "open_application", "terminate_process", "Tool:", "Arguments", "Expires" })
        {
            Assert.DoesNotContain(internalWord, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_default_lifetime_is_ten_minutes_and_is_stored_for_the_server_side_check()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), TelegramApprovalGate.DefaultLifetime);

        using var rig = new Rig(new CountingLlm(OpenNotepad, TelegramRig.Say("ok")));
        using var cancel = new CancellationTokenSource();
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), cancel.Token);
        await rig.Api.WaitForApprovalAsync(1);
        Assert.Equal("600000", rig.Harness.Scalars("SELECT CAST(expires_at - created_at AS TEXT) FROM pending_approvals").Single());
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
    }

    [Fact]
    public async Task The_approval_message_is_a_plain_request_with_no_internal_details()
    {
        using var rig = new Rig(new CountingLlm(OpenNotepad, TelegramRig.Say("ok")));
        using var cancel = new CancellationTokenSource();
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), cancel.Token);
        var buttons = await rig.Api.WaitForApprovalAsync(1);

        var message = rig.Api.Messages.Single(m => m.Buttons is not null);
        Assert.Equal("JARVIS wants to:\nClose the application 'Notepad'", message.Text);
        AssertClean(message.Text);
        var id = buttons[0].Data[2..];
        Assert.DoesNotContain(id, message.Text);
        Assert.Equal(["✅ Approve", "❌ Deny"], buttons.Select(b => b.Text));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
    }

    [Fact]
    public async Task Approve_edits_the_same_message_to_a_plain_result_without_execution_metadata()
    {
        using var rig = new Rig(new CountingLlm(OpenNotepad, TelegramRig.Say("Notepad is open")));
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("افتح Notepad"), default);
        var buttons = await rig.Api.WaitForApprovalAsync(1);

        await rig.Transport.HandleAsync(TelegramRig.Press(buttons[0].Data), default);
        await turn;

        Assert.Single(rig.Harness.Processes.Terminated);
        Assert.Equal("✅ Approved — Notepad force-closed.", rig.Api.Edits.Last());
        Assert.All(rig.Api.Edits, AssertClean);
        // Only the approval request and the Brain's own natural reply were ever sent as messages.
        Assert.Equal(2, rig.Api.Messages.Length);
        Assert.Equal("Notepad is open", rig.Api.Messages[^1].Text);
        Assert.Equal(["SUCCEEDED"], rig.Harness.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
    }

    [Fact]
    public async Task Deny_edits_the_same_message_and_sends_nothing_technical()
    {
        using var rig = new Rig(new CountingLlm(OpenNotepad, TelegramRig.Say("Okay, cancelled")));
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var buttons = await rig.Api.WaitForApprovalAsync(1);
        await rig.Transport.HandleAsync(TelegramRig.Press(buttons[1].Data), default);
        await turn;

        Assert.Equal(["❌ Denied."], rig.Api.Edits);
        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.All(rig.Api.Messages.Skip(1), m => AssertClean(m.Text));
    }

    [Fact]
    public async Task An_expired_approval_is_refused_server_side_and_the_message_says_so_plainly()
    {
        using var rig = new Rig(new CountingLlm(OpenNotepad, TelegramRig.Say("ok")));
        using var cancel = new CancellationTokenSource();
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), cancel.Token);
        var buttons = await rig.Api.WaitForApprovalAsync(1);

        rig.Time.Advance(TimeSpan.FromMinutes(9));
        // Still valid at nine minutes: the lifetime is ten.
        Assert.Equal(["Pending"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        await rig.Transport.HandleAsync(TelegramRig.Press(buttons[0].Data), default);

        Assert.Equal("⌛ Request expired.", rig.Api.Edits.Last());
        Assert.Equal(["Expired"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
        Assert.Empty(rig.Harness.Processes.Terminated);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
    }

    [Fact]
    public async Task When_nobody_answers_the_gate_expires_the_request_and_edits_the_message()
    {
        var api = new FakeTelegram();
        var time = new TestTime(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var harness = new Harness();
        var store = new PendingApprovalStore(harness.Database);
        var gate = new TelegramApprovalGate(api, store, Owner, time, TimeSpan.FromMilliseconds(150));

        var request = gate.RequestAsync(new ApprovalRequest("c1", "open_application", "Open the application 'Notepad'", "name = Notepad", "FP", "{\"name\":\"Notepad\"}"));
        await api.WaitForButtonsAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        var decision = await request;

        Assert.False(decision.Approved);
        Assert.Equal(["Expired"], harness.Scalars("SELECT state FROM pending_approvals"));
        Assert.Equal(["⌛ Request expired."], api.Edits);
    }

    [Theory]
    [InlineData(true, "close_application", "{\"target\":\"spotify\"}", "{\"status\":\"success\"}", "✅ Approved — Spotify closed.")]
    [InlineData(true, "close_application", "{\"target\":\"win-0a1b2c3d\"}", "{\"status\":\"success\"}", "✅ Approved — The window closed.")]
    [InlineData(true, "set_ui_text", "{\"element\":\"el-00000000-00000000\",\"text\":\"hello\"}", "{\"status\":\"success\"}", "✅ Approved — typed.")]
    [InlineData(true, "invoke_ui_element", "{\"element\":\"el-00000000-00000000\"}", "{\"status\":\"success\"}", "✅ Approved — done.")]
    [InlineData(false, "close_application", "{\"target\":\"notepad\"}", "{\"error\":\"Notepad did not close: it is waiting on \\\"Save changes?\\\". Nothing was forced and no answer was chosen; ask the owner what to do.\"}", "⚠️ Approved, but Notepad did not close: it is waiting on \"Save changes?\". Nothing was forced.")]
    public void New_window_and_ui_actions_are_reported_in_plain_language(bool success, string tool, string args, string content, string expected)
    {
        var text = TelegramTransport.OutcomeText(tool, args, new ToolResult(success, content));
        Assert.Equal(expected, text);
        Assert.DoesNotContain("win-", text);
        Assert.DoesNotContain("el-", text);
    }

    [Theory]
    [InlineData(true, "open_application", "{\"name\":\"notepad\"}", "{\"status\":\"success\",\"task\":\"SUCCEEDED\"}", "✅ Approved — Notepad opened.")]
    [InlineData(true, "terminate_process", "{\"name\":\"notepad\"}", "{\"status\":\"success\"}", "✅ Approved — Notepad force-closed.")]
    [InlineData(false, "open_application", "{\"name\":\"notepad\"}", "{\"error\":\"Not executed: the audit trail is unavailable, so nothing was done.\"}", "⚠️ Approved, but the action could not be completed.")]
    [InlineData(false, "open_application", "{\"name\":\"notepad\"}", "{\"error\":\"The outcome of this action is UNKNOWN: it may or may not have happened.\"}", "⚠️ The result is uncertain. JARVIS will not repeat the action automatically.")]
    public void Outcomes_are_plain_language_and_never_expose_raw_results(bool success, string tool, string args, string content, string expected)
    {
        var text = TelegramTransport.OutcomeText(tool, args, new ToolResult(success, content));
        Assert.Equal(expected, text);
        Assert.DoesNotContain("{", text);
        Assert.DoesNotContain("audit", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_failed_approved_action_shows_a_safe_plain_message_without_exception_text()
    {
        var processes = new RecordingProcesses(new ProcessInfo("notepad", 4242, 1, 1)) { OnTerminate = _ => throw new IOException("boom SECRET-DETAIL") };
        using var rig = new Rig(new CountingLlm(OpenNotepad, TelegramRig.Say("It failed")), processes: processes);
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var buttons = await rig.Api.WaitForApprovalAsync(1);
        await rig.Transport.HandleAsync(TelegramRig.Press(buttons[0].Data), default);
        await turn;

        var last = rig.Api.Edits.Last();
        Assert.StartsWith("⚠️", last);
        Assert.DoesNotContain("boom", last);
        Assert.DoesNotContain("SECRET", last);
        Assert.All(rig.Api.Edits, AssertClean);
    }

    [Fact]
    public async Task Replaying_an_old_button_changes_nothing_and_sends_only_a_short_answer()
    {
        using var rig = new Rig(new CountingLlm(OpenNotepad, TelegramRig.Say("opened")));
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var buttons = await rig.Api.WaitForApprovalAsync(1);
        await rig.Transport.HandleAsync(TelegramRig.Press(buttons[0].Data), default);
        await turn;
        var edits = rig.Api.Edits.Count;
        var sent = rig.Api.Messages.Length;

        await rig.Transport.HandleAsync(TelegramRig.Press(buttons[0].Data), default);
        await rig.Transport.HandleAsync(TelegramRig.Press(buttons[1].Data), default);

        Assert.Single(rig.Harness.Processes.Terminated);
        Assert.Equal(edits, rig.Api.Edits.Count);
        Assert.Equal(sent, rig.Api.Messages.Length);
        Assert.Equal("Already handled.", rig.Api.Answers.Last());
        Assert.Equal(["Approved"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
    }
}
