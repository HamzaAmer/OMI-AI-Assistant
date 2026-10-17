using System.Collections.Concurrent;
using Jarvis.Brain;
using Jarvis.Host;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Platform;
using Jarvis.Infrastructure.Windows;
using Jarvis.Infrastructure.Telegram;

namespace Jarvis.Infrastructure.Tests;

internal sealed class FakeTelegram : ITelegramApi
{
    public readonly ConcurrentQueue<(int Id, string Text, IReadOnlyList<TelegramButton>? Buttons)> Sent = new();
    public readonly ConcurrentQueue<string> Edits = new();
    public readonly ConcurrentQueue<string> Answers = new();
    private int _next = 100;

    public Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith<IReadOnlyList<TelegramUpdate>>(_ => [], TaskContinuationOptions.OnlyOnRanToCompletion);

    public Task<int> SendTextAsync(long chatId, string text, IReadOnlyList<TelegramButton>? buttons, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _next);
        Sent.Enqueue((id, text, buttons));
        return Task.FromResult(id);
    }

    public Task EditTextAsync(long chatId, int messageId, string text, CancellationToken cancellationToken)
    {
        Edits.Enqueue(text);
        return Task.CompletedTask;
    }

    public Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken cancellationToken)
    {
        Answers.Enqueue(text ?? string.Empty);
        return Task.CompletedTask;
    }

    public Task SendTypingAsync(long chatId, CancellationToken cancellationToken) => Task.CompletedTask;

    public readonly ConcurrentQueue<(string Path, string? Caption, byte[] Content)> Documents = new();
    public readonly ConcurrentQueue<(string Path, string? Caption)> Photos = new();
    public readonly Dictionary<string, byte[]> Downloadable = [];

    public Task SendDocumentAsync(long chatId, string path, string? caption, CancellationToken cancellationToken)
    {
        Documents.Enqueue((path, caption, File.ReadAllBytes(path)));
        return Task.CompletedTask;
    }

    public Task SendPhotoAsync(long chatId, string path, string? caption, CancellationToken cancellationToken)
    {
        Photos.Enqueue((path, caption));
        return Task.CompletedTask;
    }

    public Task DownloadFileAsync(string fileId, string destinationPath, CancellationToken cancellationToken)
    {
        File.WriteAllBytes(destinationPath, Downloadable.TryGetValue(fileId, out var bytes) ? bytes : []);
        return Task.CompletedTask;
    }

    public (int Id, string Text, IReadOnlyList<TelegramButton>? Buttons)[] Messages => [.. Sent];

    public async Task<IReadOnlyList<TelegramButton>> WaitForApprovalAsync(int number)
    {
        for (var i = 0; i < 500; i++)
        {
            var found = Messages.Where(m => m.Buttons is not null).ToArray();
            if (found.Length >= number)
            {
                return found[number - 1].Buttons!;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"approval message {number} was never sent");
    }

    public async Task<(int Id, string Text, IReadOnlyList<TelegramButton>? Buttons)> WaitForButtonsAsync()
    {
        for (var i = 0; i < 500; i++)
        {
            var found = Messages.FirstOrDefault(m => m.Buttons is not null);
            if (found.Buttons is not null)
            {
                return found;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("no approval message was sent");
    }
}

internal sealed class TestTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class CountingLlm(params LlmResponse[] script) : ILlmClient
{
    public int Calls;

    public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default) =>
        Task.FromResult(SelectorStub.IsSelector(messages) ? SelectorStub.Answer : script[Math.Min(Interlocked.Increment(ref Calls) - 1, script.Length - 1)]);
}

/// <summary>One "process": Brain, gate and transport wired as the telegram command wires them, over a harness's data directory.</summary>
internal sealed class TelegramRig : IDisposable
{
    public const long Owner = 4242;

    public readonly Harness Harness;
    public readonly FakeTelegram Api = new();
    public readonly TestTime Time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    public readonly ILlmClient LlmClient;
    public CountingLlm Llm => (CountingLlm)LlmClient;
    public readonly TelegramTransport Transport;
    public readonly BrainService Brain;
    public readonly PendingApprovalStore Store;
    private readonly bool _ownsHarness;

    public TelegramRig(ILlmClient llm, Harness? existing = null, CommandScheduler? scheduler = null)
    {
        _ownsHarness = existing is null;
        Harness = existing ?? new Harness(new RecordingProcesses(new ProcessInfo("notepad", 4242, 1, 1)));
        LlmClient = llm;
        var store = Store = new PendingApprovalStore(Harness.Database);
        var gate = new TelegramApprovalGate(Api, store, Owner, Time);
        Brain = new BrainService(llm, Harness.Registry, gate);
        Transport = new TelegramTransport(Api, Owner, Brain, gate, store, Harness.Registry, Time, TextWriter.Null, scheduler);
    }

    public static LlmResponse Call(string name, string args) => new(null, [new ToolCall("c1", name, args)], "t/model");

    public static LlmResponse Say(string text) => new(text, [], "t/model");

    public static TelegramUpdate Text(string? text, long user = Owner, long? chat = null, bool isPrivate = true) =>
        new(1, new TelegramMessage(user, chat ?? user, isPrivate, text), null);

    public static TelegramUpdate Press(string data, long user = Owner) => new(2, null, new TelegramCallback("cb", user, Owner, 7, data));

    public void Dispose()
    {
        if (_ownsHarness)
        {
            Harness.Dispose();
        }
    }
}

public class TelegramSettingsTests
{
    [Fact]
    public void Missing_or_malformed_configuration_fails_clearly_and_never_echoes_the_token()
    {
        Assert.False(TelegramSettings.TryLoad(_ => null, out _, out var noToken));
        Assert.Contains("JARVIS_TELEGRAM_BOT_TOKEN", noToken);

        Assert.False(TelegramSettings.TryLoad(n => n == "JARVIS_TELEGRAM_BOT_TOKEN" ? "SECRET-TOKEN" : null, out _, out var noOwner));
        Assert.Contains("JARVIS_TELEGRAM_ALLOWED_USER_ID", noOwner);

        foreach (var bad in new[] { "abc", "@owner", "-5", "0", "12 34", "1.5" })
        {
            Assert.False(TelegramSettings.TryLoad(n => n == "JARVIS_TELEGRAM_BOT_TOKEN" ? "SECRET-TOKEN" : bad, out _, out var message));
            Assert.Contains("numeric", message);
            Assert.DoesNotContain("SECRET-TOKEN", message);
        }

        Assert.True(TelegramSettings.TryLoad(n => n == "JARVIS_TELEGRAM_BOT_TOKEN" ? "SECRET-TOKEN" : " 123456789 ", out var ok, out _));
        Assert.Equal(123456789, ok.OwnerUserId);
        Assert.DoesNotContain("SECRET-TOKEN", ok.ToString());
    }
}

public class TelegramTransportTests
{
    private static readonly LlmResponse OpenNotepad = TelegramRig.Call("terminate_process", "{\"name\":\"notepad\"}");

    [Fact]
    public async Task Only_the_owner_can_write_or_read_personal_memory_through_telegram()
    {
        var path = Path.Combine(Path.GetTempPath(), "jarvis-tg-mem-" + Guid.NewGuid().ToString("N")[..8], "jarvis.db");
        try
        {
            using var rig = new TelegramRig(new CountingLlm(TelegramRig.Say("hi")));
            rig.Brain.LocalRouter = new LocalIntentRouter();
            var memory = Jarvis.Infrastructure.Memory.PersonalMemoryModule.Attach(rig.Harness.Registry, rig.Brain, path);

            await rig.Transport.HandleAsync(TelegramRig.Text("احفظ أني نفضل العربية", user: 999), default);
            await rig.Transport.HandleAsync(TelegramRig.Text("شن تعرف علي؟", user: 999, isPrivate: false), default);
            Assert.Empty(memory.List());
            Assert.Empty(rig.Api.Messages);

            await rig.Transport.HandleAsync(TelegramRig.Text("احفظ أني نفضل العربية"), default);
            Assert.Equal("Arabic", Assert.Single(memory.List()).Value);
            Assert.Equal("telegram", memory.Events().First().Source);
            Assert.Equal(0, rig.Llm.Calls);

            await rig.Transport.HandleAsync(TelegramRig.Text("انسَ تفضيل اللغة", user: 999), default);
            Assert.Single(memory.List());
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Only_the_owner_numeric_id_in_a_private_chat_is_served()
    {
        using var rig = new TelegramRig(new CountingLlm(TelegramRig.Say("hi")));
        await rig.Transport.HandleAsync(TelegramRig.Text("hello", user: 999), default);
        await rig.Transport.HandleAsync(TelegramRig.Text("hello", isPrivate: false), default);
        await rig.Transport.HandleAsync(TelegramRig.Text("hello", chat: -100), default);
        await rig.Transport.HandleAsync(new TelegramUpdate(3, new TelegramMessage(0, 0, true, "hello"), null), default);

        Assert.Equal(0, rig.Llm.Calls);
        Assert.Empty(rig.Api.Messages);
    }

    [Fact]
    public async Task The_owner_talks_to_the_brain_and_unsupported_content_is_ignored()
    {
        using var rig = new TelegramRig(new CountingLlm(TelegramRig.Say("Hello owner")));
        await rig.Transport.HandleAsync(TelegramRig.Text(null), default);
        await rig.Transport.HandleAsync(TelegramRig.Text("   "), default);
        Assert.Empty(rig.Api.Messages);

        await rig.Transport.HandleAsync(TelegramRig.Text("/start"), default);
        Assert.Equal(0, rig.Llm.Calls);
        Assert.Contains("JARVIS", rig.Api.Messages.Single().Text);

        await rig.Transport.HandleAsync(TelegramRig.Text("hello"), default);
        Assert.Equal(1, rig.Llm.Calls);
        Assert.Equal("Hello owner", rig.Api.Messages[^1].Text);
    }

    [Fact]
    public async Task A_read_only_question_runs_with_no_approval_and_no_task()
    {
        using var rig = new TelegramRig(new CountingLlm(TelegramRig.Call("get_system_status", "{}"), TelegramRig.Say("All fine")));
        await rig.Transport.HandleAsync(TelegramRig.Text("شن حالة جهازي؟"), default);
        Assert.Equal("All fine", rig.Api.Messages[^1].Text);
        Assert.All(rig.Api.Messages, m => Assert.Null(m.Buttons));
        Assert.Empty(rig.Harness.Scalars("SELECT id FROM tasks"));
    }

    [Fact]
    public async Task Approve_runs_the_action_once_through_the_protected_path_and_replay_does_nothing()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("Notepad is open")));
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("افتح Notepad"), default);
        var request = await rig.Api.WaitForButtonsAsync();

        // Nothing has happened yet; the request is durable and the buttons carry only an opaque id.
        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.All(request.Buttons!, b => Assert.DoesNotContain("notepad", b.Data, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["Pending"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
        var approve = request.Buttons![0].Data;

        await rig.Transport.HandleAsync(TelegramRig.Press(approve), default);
        await turn;
        await rig.Transport.HandleAsync(TelegramRig.Press(approve), default);

        Assert.Single(rig.Harness.Processes.Terminated);
        Assert.Equal(["Approved"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
        Assert.Equal(TelegramRig.Owner.ToString(), rig.Harness.Scalars("SELECT CAST(decided_by AS TEXT) FROM pending_approvals").Single());
        Assert.Equal("Notepad is open", rig.Api.Messages[^1].Text);
        Assert.Equal("Already handled.", rig.Api.Answers.Last());
        Assert.Equal(["SUCCEEDED"], rig.Harness.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.NotEmpty(rig.Harness.AuditLines);
    }

    [Fact]
    public async Task Deny_executes_nothing_and_leaves_no_task_or_audit()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("Cancelled")));
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var request = await rig.Api.WaitForButtonsAsync();
        await rig.Transport.HandleAsync(TelegramRig.Press(request.Buttons![1].Data), default);
        await turn;
        await rig.Transport.HandleAsync(TelegramRig.Press(request.Buttons[0].Data), default);

        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.Empty(rig.Harness.AuditLines);
        Assert.Empty(rig.Harness.Scalars("SELECT id FROM tasks"));
        Assert.Equal(["Denied"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
    }

    [Fact]
    public async Task Another_user_cannot_approve_and_the_request_stays_pending()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("ok")));
        using var cancel = new CancellationTokenSource();
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), cancel.Token);
        var request = await rig.Api.WaitForButtonsAsync();

        await rig.Transport.HandleAsync(TelegramRig.Press(request.Buttons![0].Data, user: 999), default);

        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.Equal(["Pending"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
        Assert.Empty(rig.Api.Answers);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
    }

    [Fact]
    public async Task An_expired_approval_cannot_be_approved()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("ok")));
        using var cancel = new CancellationTokenSource();
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), cancel.Token);
        var request = await rig.Api.WaitForButtonsAsync();

        rig.Time.Advance(TimeSpan.FromMinutes(11));
        await rig.Transport.HandleAsync(TelegramRig.Press(request.Buttons![0].Data), default);

        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.Equal(["Expired"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
        Assert.Equal("⌛ Request expired.", rig.Api.Edits.Last());
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
    }

    [Fact]
    public async Task A_corrupted_stored_request_is_refused_and_never_runs()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("ok")));
        using var cancel = new CancellationTokenSource();
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), cancel.Token);
        var request = await rig.Api.WaitForButtonsAsync();

        using (var connection = rig.Harness.Database.Open())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE pending_approvals SET arguments = '{\"name\":\"calculator\"}'";
            command.ExecuteNonQuery();
        }

        await rig.Transport.HandleAsync(TelegramRig.Press(request.Buttons![0].Data), default);

        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.Equal(["Denied"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
        Assert.Contains("could not be verified", rig.Api.Edits.Last());
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
    }

    [Fact]
    public async Task Simultaneous_duplicate_approvals_execute_exactly_once()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("opened")));
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var approve = (await rig.Api.WaitForButtonsAsync()).Buttons![0].Data;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => rig.Transport.HandleAsync(TelegramRig.Press(approve), default))));
        await turn;

        Assert.Single(rig.Harness.Processes.Terminated);
        Assert.Equal(7, rig.Api.Answers.Count(a => a == "Already handled."));
    }

    [Fact]
    public async Task A_question_asked_while_an_approval_is_pending_is_answered_at_once_and_causes_no_duplicate_side_effect()
    {
        using var rig = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Call("get_system_status", "{}"), TelegramRig.Say("status ok"), TelegramRig.Say("opened")));
        var first = rig.Transport.HandleAsync(TelegramRig.Text("open notepad"), default);
        var approve = (await rig.Api.WaitForButtonsAsync()).Buttons![0].Data;
        var second = rig.Transport.HandleAsync(TelegramRig.Text("how is my pc"), default);
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(first.IsCompleted);
        Assert.Contains(rig.Api.Messages, m => m.Text == "status ok");
        Assert.DoesNotContain(rig.Api.Messages, m => m.Text.Contains("busy"));

        await rig.Transport.HandleAsync(TelegramRig.Press(approve), default);
        await Task.WhenAll(first, second);

        Assert.Single(rig.Harness.Processes.Terminated);
        Assert.Contains(rig.Api.Messages, m => m.Text == "opened");
        Assert.Contains(rig.Api.Messages, m => m.Text == "status ok");
    }

    [Fact]
    public async Task An_approval_made_after_a_restart_runs_once_through_the_protected_path_and_the_old_button_then_does_nothing()
    {
        using var before = new TelegramRig(new CountingLlm(OpenNotepad, TelegramRig.Say("never reached")));
        using var cancel = new CancellationTokenSource();
        var turn = before.Transport.HandleAsync(TelegramRig.Text("open notepad"), cancel.Token);
        var approve = (await before.Api.WaitForButtonsAsync()).Buttons![0].Data;
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        Assert.Empty(before.Harness.Processes.Terminated);

        // "Restart": a new runtime, Brain, gate and transport over the same data directory; the Brain turn that asked is gone.
        using var restarted = new Harness(before.Harness.Processes, null, before.Harness.Directory);
        using var after = new TelegramRig(new CountingLlm(TelegramRig.Say("unused")), restarted);
        await after.Transport.HandleAsync(TelegramRig.Press(approve), default);
        await after.Transport.HandleAsync(TelegramRig.Press(approve), default);

        Assert.Equal(0, after.Llm.Calls);
        Assert.Single(before.Harness.Processes.Terminated);
        Assert.Equal(["Approved"], restarted.Scalars("SELECT state FROM pending_approvals"));
        Assert.Equal("✅ Approved — Notepad force-closed.", after.Api.Edits.Last());
        Assert.Empty(after.Api.Messages);
        Assert.Equal(["SUCCEEDED"], restarted.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.NotEmpty(restarted.AuditLines);
    }

    [Fact]
    public void Long_replies_are_split_without_losing_anything()
    {
        var text = string.Join("\n", Enumerable.Range(0, 2000).Select(i => $"line {i} " + new string('x', 20)));
        var parts = TelegramTransport.Split(text);
        Assert.True(parts.Count > 1);
        Assert.All(parts, p => Assert.True(p.Length <= TelegramTransport.MaxMessageLength));
        Assert.Equal(text.Replace("\n", string.Empty), string.Concat(parts).Replace("\n", string.Empty));
        Assert.Single(TelegramTransport.Split("short"));
    }
}

public class TelegramCommandTests
{
    private sealed class NoStatus : ISystemStatusProvider
    {
        public SystemStatus Read() => throw new InvalidOperationException("not used");
    }

    [Fact]
    public async Task Without_valid_configuration_the_command_fails_clearly_and_creates_nothing()
    {
        var error = new StringWriter();
        var code = await TelegramCommand.RunAsync(
            n => n == "GROQ_API_KEY" ? "k" : null,
            _ => throw new InvalidOperationException("no LLM"),
            _ => throw new InvalidOperationException("no Telegram client"),
            new NoStatus(), () => throw new InvalidOperationException("no runtime"), TimeProvider.System, new StringWriter(), error);
        Assert.Equal(1, code);
        Assert.Contains("JARVIS_TELEGRAM_BOT_TOKEN", error.ToString());

        error = new StringWriter();
        code = await TelegramCommand.RunAsync(
            n => n switch { "JARVIS_TELEGRAM_BOT_TOKEN" => "SECRET-TOKEN", "JARVIS_TELEGRAM_ALLOWED_USER_ID" => "abc", _ => null },
            _ => throw new InvalidOperationException("no LLM"),
            _ => throw new InvalidOperationException("no Telegram client"),
            new NoStatus(), () => throw new InvalidOperationException("no runtime"), TimeProvider.System, new StringWriter(), error);
        Assert.Equal(1, code);
        Assert.DoesNotContain("SECRET-TOKEN", error.ToString());
    }

    [Fact]
    public async Task The_command_runs_until_cancelled_and_stops_cleanly_without_printing_secrets()
    {
        using var harness = new Harness();
        var output = new StringWriter();
        using var cancel = new CancellationTokenSource();
        var run = TelegramCommand.RunAsync(
            n => n switch { "JARVIS_TELEGRAM_BOT_TOKEN" => "SECRET-TOKEN", "JARVIS_TELEGRAM_ALLOWED_USER_ID" => "4242", "GROQ_API_KEY" => "SECRET-KEY", _ => null },
            _ => new CountingLlm(TelegramRig.Say("hi")),
            _ => new FakeTelegram(),
            new NoStatus(), () => harness.Runtime, TimeProvider.System, output, new StringWriter(), cancel.Token);
        await Task.Delay(100);
        Assert.False(run.IsCompleted);
        await cancel.CancelAsync();
        Assert.Equal(0, await run);
        Assert.Contains("Stopped.", output.ToString());
        Assert.DoesNotContain("SECRET", output.ToString());
    }
}
