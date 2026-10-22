using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Omi.Brain;
using Omi.Infrastructure.Memory;
using Omi.Infrastructure.Runtime;
using Omi.Infrastructure.Telegram;
using Omi.Ipc;
using Omi.Memory;
using Omi.Runtime;
using Omi.Intelligence;
using Omi.Scheduling;
using Omi.Shell;

namespace Omi.Shell.Tests;

/// <summary>Telegram without the network: delivers pushed updates like a long poll, can fail polls, and counts concurrent pollers.</summary>
internal sealed class ScriptedTelegram : ITelegramApi
{
    private readonly System.Threading.Channels.Channel<TelegramUpdate> _updates = System.Threading.Channels.Channel.CreateUnbounded<TelegramUpdate>();
    private int _next = 100;
    private int _polling;
    private int _maxConcurrent;
    private int _pollCalls;
    private int _failNext;

    public readonly ConcurrentQueue<(int Id, string Text, IReadOnlyList<TelegramButton>? Buttons)> Sent = new();
    public readonly ConcurrentQueue<string> Edits = new();
    public readonly ConcurrentQueue<int> PollTimeouts = new();

    public int PollCalls => Volatile.Read(ref _pollCalls);

    public int MaxConcurrentPolls => Volatile.Read(ref _maxConcurrent);

    /// <summary>The next <paramref name="count"/> polls throw, like a network failure.</summary>
    public void FailNextPolls(int count) => Volatile.Write(ref _failNext, count);

    public void Push(TelegramUpdate update) => _updates.Writer.TryWrite(update);

    public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var now = Interlocked.Increment(ref _polling);
        Interlocked.Increment(ref _pollCalls);
        PollTimeouts.Enqueue(timeoutSeconds);
        int seen;
        while (now > (seen = Volatile.Read(ref _maxConcurrent)) && Interlocked.CompareExchange(ref _maxConcurrent, now, seen) != seen)
        {
        }

        try
        {
            if (Volatile.Read(ref _failNext) > 0 && Interlocked.Decrement(ref _failNext) >= 0)
            {
                throw new HttpRequestException("simulated network failure");
            }

            // A short "long poll": returns the pushed updates, or an empty batch after a moment, as Telegram does after its timeout.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(TimeSpan.FromMilliseconds(250));
            var batch = new List<TelegramUpdate>();
            try
            {
                batch.Add(await _updates.Reader.ReadAsync(wait.Token));
                while (_updates.Reader.TryRead(out var more))
                {
                    batch.Add(more);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            return batch;
        }
        finally
        {
            Interlocked.Decrement(ref _polling);
        }
    }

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

    public Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken cancellationToken) => Task.CompletedTask;

    // ---- voice notes: a fake file source (nothing is downloaded from Telegram)
    public byte[] VoiceBytes = [1, 2, 3, 4, 5, 6, 7, 8];
    public Exception? DownloadFails;
    public int Downloads;
    public byte[]? LastDownloaded;

    public Task<byte[]> DownloadBytesAsync(string fileId, long maxBytes, CancellationToken cancellationToken)
    {
        if (DownloadFails is not null)
        {
            throw DownloadFails;
        }

        Interlocked.Increment(ref Downloads);
        LastDownloaded = (byte[])VoiceBytes.Clone();
        return Task.FromResult(LastDownloaded);
    }

    public Task SendTypingAsync(long chatId, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>One real runtime (single-instance lock, named pipe, scheduler, memory, approvals, Telegram transport) in a temp profile.</summary>
internal sealed class RuntimeFixture : IAsyncDisposable
{
    public const long Owner = 4242;

    private readonly List<RemoteRuntime> _clients = [];

    public required string Directory { get; init; }

    public required string Pipe { get; init; }

    public RuntimeHostApp? App { get; set; }

    public required ScriptedTelegram Api { get; init; }

    public TelegramTransport Transport { get; set; } = null!;

    public PersonalMemory Memory { get; set; } = null!;

    public readonly List<string> Executed = [];

    public readonly TaskCompletionSource ReleaseSlow = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ToolRegistry Registry { get; set; } = null!;

    /// <summary>Voice-note support of the Telegram transport in this test runtime (null: voice notes are not set up).</summary>
    public TelegramVoiceNotes? VoiceNotes { get; set; }

    /// <summary>Builds the voice transport for a test runtime (null: no voice). It receives the bridge the runtime binds to its IPC service.</summary>
    public Func<VoiceBridge, VoiceRuntime>? VoiceFactory { get; set; }

    /// <summary>The durable scheduler of this runtime when it was started with scheduling (a manual clock in tests).</summary>
    public SchedulerService? Scheduler { get; set; }

    public IApprovalAuthority? Authority { get; set; }

    /// <summary>The personal agent of this runtime when it was started with scheduling (same database, a manual clock).</summary>
    public PersonalAgent? Agent { get; set; }

    /// <summary>The morning brief and heads-up loop of this runtime when it was started with scheduling (ticked by hand in tests).</summary>
    public ProactiveService? Proactive { get; set; }

    /// <summary>The owner's calendar for the brief and heads-ups when a test gives one (a fake: nothing reaches Google).</summary>
    public ICalendarFeed? Calendar { get; set; }

    /// <summary>The agent runtime of this runtime when a test gives one (the hidden agent_task tool is registered for it).</summary>
    public Omi.Agents.AgentRuntime? Tasks { get; set; }

    /// <summary>The scripted text provider of this runtime (its recorded user texts prove whether a command ever reached a model).</summary>
    public RoutedLlm Llm { get; private set; } = null!;

    public static RuntimeFixture Create(string? directory = null)
    {
        var dir = directory ?? Path.Combine(Path.GetTempPath(), "omi-rt-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(dir);
        return new RuntimeFixture { Directory = dir, Pipe = "OMI.Test." + Guid.NewGuid().ToString("N"), Api = new ScriptedTelegram() };
    }

    public string DatabasePath => Path.Combine(Directory, "omi.db");

    /// <summary>Starts (or restarts) the runtime process-equivalent in this test process.</summary>
    public RuntimeHostApp? StartRuntime(Func<string, (string Tool, string Arguments)?>? plan = null, Func<string, bool>? fail = null, string? answer = null, bool polling = false, TimeProvider? scheduleTime = null)
    {
        var database = new SqliteDatabase(DatabasePath);
        var store = new PendingApprovalStore(database);
        var gate = new TelegramApprovalGate(Api, store, Owner, TimeProvider.System);
        Registry = new ToolRegistry(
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
                args => $"Change \"{args.GetString("name")}\"?"),
            new ToolDefinition(
                "slow_thing",
                "Waits.",
                [new ToolParameter("name", "n", ToolParameterKind.String, true, 64)],
                ToolSafety.ReadOnlySafe,
                async (args, token) =>
                {
                    await ReleaseSlow.Task.WaitAsync(token);
                    return ToolResult.Ok(new { status = "success", name = args.GetString("name") });
                },
                _ => "Working"),
        ]);
        if (Tasks is not null)
        {
            Registry.Register(AgentTaskTools.CreateAll(() => Tasks));
        }

        var llm = new RoutedLlm(plan ?? (_ => null), text => answer ?? "from model: " + text, fail);
        Llm = llm;
        var scheduler = new CommandScheduler(6);
        var brain = new BrainService(llm, Registry, new SlotReleasingApprovalGate(gate)) { LocalRouter = new LocalIntentRouter() };
        Memory = PersonalMemoryModule.Attach(Registry, brain, DatabasePath, new KeyedProtector(0x33));
        Transport = new TelegramTransport(Api, Owner, brain, gate, store, Registry, TimeProvider.System, TextWriter.Null, scheduler, voiceNotes: VoiceNotes);
        var authority = new TelegramApprovalAuthority(gate);
        Authority = authority;
        RuntimeActivityChannel? desktopReminders = null;
        RuntimeNoticeChannel? desktopNotices = null;
        Proactive = null;
        if (scheduleTime is not null)
        {
            Scheduler?.Dispose();
            Scheduler = new SchedulerService(new SqliteScheduleStore(database), scheduleTime);
            Scheduler.SetTimeZone("UTC");
            var agentEnvironment = new RuntimeAgentEnvironment(Scheduler) { Memory = () => Memory };
            Agent = new PersonalAgent(new SqliteAgentStore(database), scheduleTime, agentEnvironment);
            Registry.Register(ScheduleTools.CreateAll(Scheduler, new FocusScheduleLinker(Agent)));
            Registry.Register(AgentTools.CreateAll(Agent));
            brain.AgentContext = new AgentContextAdapter(Agent);
            desktopReminders = new RuntimeActivityChannel();
            Scheduler.Handler = new ScheduledOccurrenceHandler(
                [desktopReminders, new TelegramReminderChannel(Api, Owner)],
                (request, trace, ct) => RuntimeComposition.RunScheduledAsync(scheduler, brain, request, trace, ct),
                authority,
                null,
                new JournalExecutionFacts(new ExecutionJournal(database)));
            var proactivity = new Proactivity(Scheduler);
            Registry.Register(ProactiveTools.CreateAll(proactivity, Agent, Calendar));
            desktopNotices = new RuntimeNoticeChannel();
            Proactive = new ProactiveService(proactivity, Agent, [desktopNotices, new TelegramNoticeChannel(Api, Owner)], scheduleTime, calendar: Calendar);
        }

        var parts = new RuntimeParts
        {
            Brain = brain,
            Scheduler = scheduler,
            Schedules = Scheduler,
            Agent = Agent,
            Tasks = Tasks,
            Authority = authority,
            Memory = Memory,
            Status = new FixedStatus(),
            Apps = new NoApps(),
        };
        VoiceBridge? bridge = VoiceFactory is null ? null : new VoiceBridge(parts.Authority);
        App = RuntimeHostApp.Start(
            new RuntimeStartOptions
            {
                DataDirectory = Directory,
                PipeName = Pipe,
                Build = new RuntimeBuild
                {
                    Parts = parts,
                    Telegram = polling ? Transport : null,
                    DesktopReminders = desktopReminders,
                    Proactive = Proactive,
                    DesktopNotices = desktopNotices,
                    Voice = bridge is null ? null : VoiceFactory!(bridge),
                    VoiceBridge = bridge,
                },
            },
            out _);
        return App;
    }

    /// <summary>A Desktop-equivalent: the real shell over the real pipe.</summary>
    public async Task<(ShellCore Core, RemoteRuntime Runtime)> OpenDesktopAsync()
    {
        var (core, runtime) = RemoteShell.Create(new SerialDispatcher(), Pipe, null, autoStart: false);
        _clients.Add(runtime);
        await ShellRig.Until(() => runtime.Link == RuntimeLink.Connected, 10);
        return (core, runtime);
    }

    public async Task CloseDesktopAsync(RemoteRuntime runtime)
    {
        await runtime.DisposeAsync();
        _clients.Remove(runtime);
    }

    public Task TelegramSays(string text) =>
        Transport.HandleAsync(new TelegramUpdate(1, new TelegramMessage(Owner, Owner, true, text), null), default);

    public Task TelegramPresses(string data) =>
        Transport.HandleAsync(new TelegramUpdate(2, null, new TelegramCallback("cb", Owner, Owner, 7, data)), default);

    public string? LastTelegramText => Api.Sent.LastOrDefault().Text;

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients.ToList())
        {
            await client.DisposeAsync();
        }

        if (App is not null)
        {
            await App.DisposeAsync();
        }

        try
        {
            System.IO.Directory.Delete(Directory, true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FixedStatus : IStatusSource
    {
        public Task<StatusSnapshot> ReadAsync(bool full, CancellationToken cancellationToken) => Task.FromResult(new StatusSnapshot { CpuPercent = 7 });
    }

    private sealed class NoApps : IAppSource
    {
        public IReadOnlyList<AppItem> Read() => [];
    }
}

public class AlwaysOnRuntimeTests
{
    private static string ApproveData(RuntimeFixture f) =>
        f.Api.Sent.Last(m => m.Buttons is { Count: > 0 }).Buttons![0].Data;

    [Fact]
    public async Task One_runtime_owns_the_profile_and_a_second_is_refused_cleanly()
    {
        await using var f = RuntimeFixture.Create();
        Assert.NotNull(f.StartRuntime());

        var second = RuntimeHostApp.Start(new RuntimeStartOptions { DataDirectory = f.Directory, PipeName = f.Pipe + "x" }, out var problem);

        Assert.Null(second);
        Assert.Contains("already running", problem);
    }

    [Fact]
    public async Task The_desktop_runs_a_local_command_through_the_runtime_and_the_state_lives_there()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();
        var (core, _) = await f.OpenDesktopAsync();

        var command = core.Submit("احفظ أني نفضل العربية");
        await ShellRig.Until(() => command.IsFinished);

        Assert.Equal("حفظتها. بنستخدم العربية كلغتك المفضلة.", command.Reply);
        Assert.Equal("Arabic", f.Memory.Get("preferred_language")!.Value);
    }

    [Fact]
    public async Task Closing_the_desktop_leaves_the_runtime_and_telegram_working_and_a_reopened_desktop_sees_the_history()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();
        var (_, first) = await f.OpenDesktopAsync();
        await f.CloseDesktopAsync(first);
        await ShellRig.Until(() => f.App!.Service.ClientCount == 0);

        await f.TelegramSays("احفظ أن مشروعي الرئيسي حالياً هو OMI");
        await f.TelegramSays("شن مشروعي الرئيسي");
        Assert.Equal("مشروعك الرئيسي هو OMI.", f.LastTelegramText);

        var (core, _) = await f.OpenDesktopAsync();
        // The replay arrives in order over the pipe: wait for the exact entry, not for "some" history (a count is racy under load).
        await ShellRig.Until(() => core.Conversation.Any(c => c.Reply == "مشروعك الرئيسي هو OMI." && c.Origin == CommandOrigin.Telegram));
        Assert.Contains(core.Conversation, c => c.Reply == "مشروعك الرئيسي هو OMI." && c.Origin == CommandOrigin.Telegram);
        Assert.Equal("OMI", core.MemoryGroups.SelectMany(g => g.Items).Single().Value);
    }

    [Fact]
    public async Task An_approval_raised_by_telegram_while_the_desktop_is_closed_is_pending_when_it_reconnects_and_the_desktop_resolves_it()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(t => t.StartsWith("change ", StringComparison.Ordinal) ? ("change_thing", $"{{\"name\":\"{t[7..]}\"}}") : null);
        var turn = f.TelegramSays("change report");
        await ShellRig.Until(() => f.Api.Sent.Any(m => m.Buttons is { Count: > 0 }));

        var (core, _) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => core.Conversation.Any(c => c.Approvals.Any(a => a.IsPending)));
        var command = core.Conversation.First(c => c.Approvals.Any());
        Assert.Empty(f.Executed);

        command.Approvals.First().ApproveCommand.Execute(null);
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["change:report"], f.Executed);
        await ShellRig.Until(() => command.Approvals.All(a => !a.IsPending));
        Assert.Equal(1, f.Api.Sent.Count(m => m.Buttons is { Count: > 0 }));
    }

    [Fact]
    public async Task A_telegram_tap_resolves_the_same_approval_the_desktop_shows()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(t => t.StartsWith("change ", StringComparison.Ordinal) ? ("change_thing", $"{{\"name\":\"{t[7..]}\"}}") : null);
        var (core, _) = await f.OpenDesktopAsync();
        var turn = f.TelegramSays("change notes");
        await ShellRig.Until(() => core.Conversation.Any(c => c.Approvals.Any(a => a.IsPending)));

        await f.TelegramPresses(ApproveData(f));
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        var card = core.Conversation.SelectMany(c => c.Approvals).Single();
        await ShellRig.Until(() => !card.IsPending);
        Assert.Equal(ApprovalCardState.Approved, card.State);
        Assert.Equal(["change:notes"], f.Executed);
    }

    [Fact]
    public async Task Deciding_an_approval_from_a_thread_with_a_blocking_UI_context_does_not_deadlock()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(t => t.StartsWith("change ", StringComparison.Ordinal) ? ("change_thing", $"{{\"name\":\"{t[7..]}\"}}") : null);
        var (core, runtime) = await f.OpenDesktopAsync();
        var turn = f.TelegramSays("change ui-thread");
        await ShellRig.Until(() => core.Conversation.Any(c => c.Approvals.Any(a => a.IsPending)));
        var id = core.Conversation.SelectMany(c => c.Approvals).First().Id;

        // A WPF-like thread: its context never runs a posted continuation while the thread itself is blocked.
        var decided = new TaskCompletionSource<(bool Result, long Milliseconds)>();
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NeverPumpedContext());
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var result = runtime.Decide(id, true);
            decided.SetResult((result, clock.ElapsedMilliseconds));
        });
        thread.Start();

        var (ok, milliseconds) = await decided.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await turn.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(ok);
        Assert.True(milliseconds < 2000, $"{milliseconds} ms");
        Assert.Equal(["change:ui-thread"], f.Executed);
    }

    private sealed class NeverPumpedContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Dropped on purpose: a continuation that needs this context would wait forever.
        }
    }

    [Fact]
    public async Task Memory_changes_from_telegram_and_the_desktop_reach_each_other()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();
        var (core, _) = await f.OpenDesktopAsync();

        await f.TelegramSays("احفظ أني نفضل العربية");
        await ShellRig.Until(() => core.MemoryGroups.Count == 1);

        core.MemoryGroups[0].Items[0].ForgetCommand.Execute(null);
        await ShellRig.Until(() => f.Memory.Get("preferred_language") is null);
        await f.TelegramSays("شن لغتي المفضلة");
        Assert.Equal("ما عنديش لغة مفضلة محفوظة ليك.", f.LastTelegramText);
    }

    [Fact]
    public async Task A_memory_import_is_previewed_approved_and_applied_across_the_pipe_and_readable_from_telegram()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();
        var (core, _) = await f.OpenDesktopAsync();
        var file = Path.Combine(f.Directory, "profile.json");
        File.WriteAllText(file, """{"schema":1,"profile":{"identity":{"preferred_language":"Arabic"},"projects":{"main_project":"OMI"},"other":{"wifi_password":"abc123"}}}""");

        core.PrepareImport(file);

        Assert.True(core.ImportPreview!.CanImport);
        Assert.StartsWith("New: 2 · Updates: 0 · Unchanged: 0 · Rejected: 1", core.ImportPreview.Summary);
        Assert.Empty(f.Memory.List());
        var command = core.ConfirmImport()!;
        await ShellRig.Until(() => command.Approvals.Any(a => a.IsPending));
        Assert.Empty(f.Memory.List());

        command.Approvals.First().ApproveCommand.Execute(null);
        await ShellRig.Until(() => command.IsFinished);

        Assert.Equal(2, f.Memory.List().Count);
        await f.TelegramSays("شن لغتي المفضلة");
        Assert.Equal("لغتك المفضلة هي العربية.", f.LastTelegramText);
    }

    [Fact]
    public async Task Local_commands_and_provider_backed_commands_both_run_in_the_runtime()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(answer: "إجابة من النموذج");
        var (core, _) = await f.OpenDesktopAsync();

        var local = core.Submit("احفظ أني نفضل العربية");
        var model = core.Submit("اشرحلي الفرق بين الذاكرة والتخزين");
        await ShellRig.Until(() => local.IsFinished && model.IsFinished);

        Assert.Equal("إجابة من النموذج", model.Reply);
        Assert.Contains("حفظتها", local.Reply);
    }

    [Fact]
    public async Task With_every_provider_down_local_commands_still_work_through_the_runtime()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(fail: _ => true);
        var (core, _) = await f.OpenDesktopAsync();

        var command = core.Submit("احفظ أني نفضل العربية");
        await ShellRig.Until(() => command.IsFinished);

        Assert.Equal(CommandPhase.Completed, command.Phase);
        Assert.Contains("حفظتها", command.Reply);
    }

    [Fact]
    public async Task A_dropped_runtime_is_detected_commands_fail_honestly_and_the_desktop_reconnects_to_a_restarted_one()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();
        var (core, runtime) = await f.OpenDesktopAsync();
        Assert.True(core.IsOnline);

        await f.App!.DisposeAsync();
        await ShellRig.Until(() => runtime.Link != RuntimeLink.Connected, 10);
        var failed = core.Submit("احفظ أني نفضل العربية");
        await ShellRig.Until(() => failed.IsFinished);
        Assert.Equal(CommandPhase.Failed, failed.Phase);
        Assert.Contains("offline", failed.Reply, StringComparison.OrdinalIgnoreCase);
        Assert.False(core.IsOnline);

        f.StartRuntime();
        await ShellRig.Until(() => runtime.Link == RuntimeLink.Connected, 20);
        var again = core.Submit("احفظ أني نفضل العربية");
        await ShellRig.Until(() => again.IsFinished);
        Assert.Equal(CommandPhase.Completed, again.Phase);
        Assert.True(core.IsOnline);
    }

    [Fact]
    public async Task Memory_survives_a_runtime_restart_and_telegram_reads_it()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();
        await f.TelegramSays("احفظ أني نفضل العربية");
        await f.App!.DisposeAsync();

        f.StartRuntime();
        await f.TelegramSays("شن لغتي المفضلة");

        Assert.Equal("لغتك المفضلة هي العربية.", f.LastTelegramText);
    }

    [Fact]
    public async Task A_running_command_survives_a_desktop_reconnect_and_finishes_in_the_replayed_view()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(t => t.StartsWith("slow ", StringComparison.Ordinal) ? ("slow_thing", "{\"name\":\"x\"}") : null);
        var (core, runtime) = await f.OpenDesktopAsync();
        var command = core.Submit("slow job");
        await ShellRig.Until(() => core.Tasks.Count == 1 || command.Phase == CommandPhase.Executing);
        await f.CloseDesktopAsync(runtime);

        var (second, _) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => second.Conversation.Any(c => c.IsRunning));
        f.ReleaseSlow.SetResult();

        await ShellRig.Until(() => second.Conversation.Any(c => c.IsFinished && c.OwnerText == "slow job"));
    }

    [Fact]
    public async Task A_client_with_another_protocol_version_is_refused_with_a_plain_message()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();
        var client = await IpcClient.ConnectAsync(f.Pipe, TimeSpan.FromSeconds(3));
        Assert.NotNull(client);
        await using var probeClient = client;

        var reply = await client!.RequestAsync(Msg.Hello, new HelloBody(IpcProtocol.Version + 41, "old"), TimeSpan.FromSeconds(3));

        var hello = reply.Read<HelloReply>()!;
        Assert.False(hello.Ok);
        Assert.Equal(IpcProtocol.VersionMismatchMessage, hello.Message);
    }

    [Fact]
    public async Task Oversized_and_malformed_messages_are_rejected_by_the_channel()
    {
        using var buffer = new MemoryStream();
        var channel = new IpcChannel(buffer);
        var huge = new string('a', IpcProtocol.MaxFrameBytes + 10);
        await Assert.ThrowsAsync<IpcProtocolException>(() => channel.SendAsync(IpcEnvelope.Create("x", new { huge })));

        var bad = new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F, 1, 2, 3]);
        await Assert.ThrowsAsync<IpcProtocolException>(() => new IpcChannel(bad).ReceiveAsync());

        var junk = new MemoryStream([.. BitConverter.GetBytes(3), (byte)'a', (byte)'b', (byte)'c']);
        await Assert.ThrowsAsync<IpcProtocolException>(() => new IpcChannel(junk).ReceiveAsync());
    }

    [Fact]
    public async Task An_oversized_import_file_never_reaches_policy_and_the_preview_says_so()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();
        var (core, _) = await f.OpenDesktopAsync();
        var file = Path.Combine(f.Directory, "big.json");
        File.WriteAllText(file, "{\"schema\":1,\"profile\":{\"other\":{\"x\":\"" + new string('a', MemoryImportParser.MaxFileCharacters + 100) + "\"}}}");

        core.PrepareImport(file);

        Assert.True(core.ImportPreview!.HasError);
        Assert.Empty(f.Memory.List());
    }

    [Fact]
    public async Task Shutdown_is_graceful_releases_the_profile_and_a_pending_approval_does_not_run()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(t => t.StartsWith("change ", StringComparison.Ordinal) ? ("change_thing", $"{{\"name\":\"{t[7..]}\"}}") : null);
        var turn = f.TelegramSays("change secret-report");
        await ShellRig.Until(() => f.Api.Sent.Any(m => m.Buttons is { Count: > 0 }));
        var (_, runtime) = await f.OpenDesktopAsync();

        Assert.True(await runtime.StopRuntimeAsync());
        await f.App!.StopRequested.WaitAsync(TimeSpan.FromSeconds(5));
        await f.App.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Empty(f.Executed);
        var next = RuntimeHostApp.Start(new RuntimeStartOptions { DataDirectory = f.Directory, PipeName = f.Pipe }, out var problem);
        Assert.Null(problem);
        await next!.DisposeAsync();
        _ = turn;
    }

    [Fact]
    public async Task Health_reports_online_telegram_approvals_and_clients_without_secrets()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(t => t.StartsWith("change ", StringComparison.Ordinal) ? ("change_thing", $"{{\"name\":\"{t[7..]}\"}}") : null);
        var (_, runtime) = await f.OpenDesktopAsync();
        _ = f.TelegramSays("change a");
        await ShellRig.Until(() => runtime.Health is { PendingApprovals: 1 });

        var health = runtime.Health!;
        Assert.True(health.Online);
        Assert.True(health.MemoryReady);
        Assert.Equal(IpcProtocol.Version, health.Protocol);
        Assert.True(health.Clients >= 1);
        Assert.DoesNotContain("token", JsonSerializer.Serialize(health), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_wire_contract_has_no_field_that_could_carry_a_key_or_token_and_the_client_owns_no_runtime_state()
    {
        var names = typeof(IpcProtocol).Assembly.GetTypes()
            .SelectMany(t => t.GetProperties().Select(p => p.Name))
            .Concat(typeof(IpcProtocol).Assembly.GetTypes().SelectMany(t => t.GetConstructors().SelectMany(c => c.GetParameters().Select(p => p.Name ?? string.Empty))))
            .ToList();
        // Memory fact "Key" is a name; what must never exist is anything shaped like a credential.
        string[] credentialWords = ["ApiKey", "Secret", "Password", "BotToken", "AccessToken", "Credential", "Bearer"];
        Assert.DoesNotContain(names, n => credentialWords.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase)));

        var fields = typeof(RemoteRuntime).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Select(f => f.FieldType).ToList();
        Assert.DoesNotContain(fields, t => t == typeof(BrainService) || t == typeof(PersonalMemory) || t == typeof(CommandScheduler));
    }

    [Fact]
    public void Runtime_and_desktop_startup_are_separate_owner_controlled_entries()
    {
        var key = @"Software\OMI.Tests\Run-" + Guid.NewGuid().ToString("N")[..8];
        var startup = new StartupRegistration(key);
        try
        {
            Assert.False(startup.IsEnabled(StartupRegistration.RuntimeName));
            Assert.True(startup.Set(StartupRegistration.RuntimeName, "\"C:\\x\\Omi.RuntimeHost.exe\""));
            Assert.True(startup.IsEnabled(StartupRegistration.RuntimeName));
            Assert.False(startup.IsEnabled(StartupRegistration.DesktopName));

            Assert.True(startup.Set(StartupRegistration.RuntimeName, null));
            Assert.False(startup.IsEnabled(StartupRegistration.RuntimeName));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\OMI.Tests", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void A_start_at_login_entry_made_under_the_old_name_moves_to_the_new_name_and_the_new_program()
    {
        var key = @"Software\OMI.Tests\Run-" + Guid.NewGuid().ToString("N")[..8];
        var startup = new StartupRegistration(key);
        try
        {
            Assert.True(startup.Set(StartupRegistration.LegacyDesktopName, "\"C:\\old\\Gone.Desktop.exe\" --minimized"));

            // No entry under the old name: nothing happens. An entry under it: it is re-registered for the current program and removed.
            startup.MigrateLegacy(StartupRegistration.LegacyRuntimeName, StartupRegistration.RuntimeName, "\"C:\\x\\Omi.RuntimeHost.exe\"");
            Assert.False(startup.IsEnabled(StartupRegistration.RuntimeName));

            startup.MigrateLegacy(StartupRegistration.LegacyDesktopName, StartupRegistration.DesktopName, "\"C:\\x\\Omi.Desktop.exe\" --minimized");
            Assert.True(startup.IsEnabled(StartupRegistration.DesktopName));
            Assert.False(startup.IsEnabled(StartupRegistration.LegacyDesktopName));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\OMI.Tests", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task A_runtime_that_was_just_launched_is_given_time_to_open_its_pipe_instead_of_being_launched_again()
    {
        var launcher = new CountingLauncher();
        await using var runtime = new RemoteRuntime("OMI.Test.none." + Guid.NewGuid().ToString("N"), launcher);
        runtime.Start();

        await Task.Delay(TimeSpan.FromSeconds(5));

        Assert.Equal(1, launcher.Launches);
    }

    [Fact]
    public async Task Auto_start_is_bounded_a_missing_runtime_is_launched_at_most_three_times()
    {
        var launcher = new CountingLauncher();
        await using var runtime = new RemoteRuntime("OMI.Test.none." + Guid.NewGuid().ToString("N"), launcher);
        runtime.Start();

        await Task.Delay(TimeSpan.FromSeconds(6));

        Assert.InRange(launcher.Launches, 1, 3);
        Assert.NotEqual(RuntimeLink.Connected, runtime.Link);
    }

    private sealed class CountingLauncher : IRuntimeLauncher
    {
        private int _count;

        public int Launches => Volatile.Read(ref _count);

        public bool TryLaunch()
        {
            Interlocked.Increment(ref _count);
            return true;
        }
    }
}

/// <summary>The local link's speed budgets, measured on their own so the numbers belong to OMI and not to the tests running beside it.</summary>
[Collection("LatencySensitive")]
public class RuntimeLatencyTests
{
    [Fact]
    public async Task Connecting_pinging_and_a_local_command_are_fast()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (core, runtime) = await f.OpenDesktopAsync();
        var connect = clock.ElapsedMilliseconds;

        var client = await IpcClient.ConnectAsync(f.Pipe, TimeSpan.FromSeconds(3));
        await using var probeClient = client;
        await client!.RequestAsync(Msg.Hello, new HelloBody(IpcProtocol.Version, "probe"), TimeSpan.FromSeconds(3));
        await client.RequestAsync(Msg.Ping, null, TimeSpan.FromSeconds(3));
        clock.Restart();
        for (var i = 0; i < 50; i++)
        {
            await client.RequestAsync(Msg.Ping, null, TimeSpan.FromSeconds(3));
        }

        var ping = clock.Elapsed.TotalMilliseconds / 50;

        var warm = core.Submit("احفظ أني نفضل العربية");
        await ShellRig.Until(() => warm.IsFinished);
        clock.Restart();
        var command = core.Submit("شن لغتي المفضلة");
        await ShellRig.Until(() => command.IsFinished);
        var local = clock.ElapsedMilliseconds;

        if (Environment.GetEnvironmentVariable("PROBE_OUT") is { Length: > 0 } probe)
        {
            File.WriteAllText(probe, $"connect {connect} ms, ping {ping:0.0} ms, local command {local} ms");
        }

        Assert.True(connect < 3000, $"connect {connect} ms");
        Assert.True(ping < 50, $"ping {ping} ms");
        Assert.True(local < 1500, $"local {local} ms");
    }
}

/// <summary>Telegram belongs to the runtime: nothing a Desktop does (connect, close, crash) may start, stop or duplicate it.</summary>
public class TelegramLifetimeTests
{
    private static TelegramUpdate Message(string text) => new(1, new TelegramMessage(RuntimeFixture.Owner, RuntimeFixture.Owner, true, text), null);

    [Fact]
    public async Task With_no_desktop_connected_the_runtime_keeps_polling_and_answers_a_telegram_command_then_the_desktop_returns()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(polling: true);
        f.Memory.Save(new MemoryCandidate(MemoryCategory.Projects, "main_project", "OMI"), "test");

        var (_, first) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => first.Health is { Telegram: "Connected" }, 10);
        await f.CloseDesktopAsync(first);
        await ShellRig.Until(() => f.App!.Service.ClientCount == 0);
        var before = f.Api.PollCalls;
        await Task.Delay(800);
        Assert.True(f.Api.PollCalls > before, "the poll loop kept running with no client connected");

        f.Api.Push(Message("شن مشروعي الرئيسي؟"));
        await ShellRig.Until(() => f.Api.Sent.Any(m => m.Text == "مشروعك الرئيسي هو OMI."), 10);

        var (core, second) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => second.Health is { Telegram: "Connected" }, 10);
        await ShellRig.Until(() => core.Conversation.Any(c => c.Reply == "مشروعك الرئيسي هو OMI."), 10);
    }

    [Fact]
    public async Task A_healthy_link_shows_connected_after_an_immediate_first_poll_not_after_a_whole_long_poll()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(polling: true);
        var (_, runtime) = await f.OpenDesktopAsync();

        await ShellRig.Until(() => runtime.Health is { Telegram: "Connected" }, 10);
        await ShellRig.Until(() => f.Api.PollTimeouts.Count >= 2, 10);

        var timeouts = f.Api.PollTimeouts.ToArray();
        Assert.Equal(0, timeouts[0]);
        Assert.Contains(30, timeouts);
    }

    [Fact]
    public async Task A_local_telegram_command_needs_no_provider_while_the_desktop_is_closed()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(fail: _ => true, polling: true);

        f.Api.Push(Message("احفظ أني نفضل العربية"));
        await ShellRig.Until(() => f.Api.Sent.Any(m => m.Text.Contains("حفظتها")), 10);
        f.Api.Push(Message("شن لغتي المفضلة"));

        await ShellRig.Until(() => f.Api.Sent.Any(m => m.Text == "لغتك المفضلة هي العربية."), 10);
    }

    [Fact]
    public async Task Telegram_health_follows_transport_failure_and_recovers_by_itself()
    {
        await using var f = RuntimeFixture.Create();
        f.Api.FailNextPolls(2);
        f.StartRuntime(polling: true);
        var (_, runtime) = await f.OpenDesktopAsync();

        await ShellRig.Until(() => runtime.Health is { Telegram: "Connected" }, 20);

        Assert.True(f.Api.PollCalls >= 3);
    }

    [Fact]
    public async Task There_is_one_poller_however_many_desktops_connect_and_leave()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(polling: true);

        var (_, a) = await f.OpenDesktopAsync();
        var (_, b) = await f.OpenDesktopAsync();
        var (_, c) = await f.OpenDesktopAsync();
        await Task.Delay(700);
        await f.CloseDesktopAsync(b);
        await f.CloseDesktopAsync(a);
        await Task.Delay(500);

        Assert.Equal(1, f.Api.MaxConcurrentPolls);
        Assert.NotNull(c);
    }

    [Fact]
    public async Task Only_an_explicit_runtime_stop_ends_polling()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime(polling: true);
        var (_, runtime) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => f.Api.PollCalls >= 2, 10);

        Assert.True(await runtime.StopRuntimeAsync());
        await f.App!.StopRequested.WaitAsync(TimeSpan.FromSeconds(5));
        await f.App.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        var stopped = f.Api.PollCalls;
        await Task.Delay(700);

        Assert.Equal(stopped, f.Api.PollCalls);
    }

    [Fact]
    public void The_production_runtime_builds_Telegram_from_the_environment_and_without_it_does_not()
    {
        var directory = Path.Combine(Path.GetTempPath(), "omi-rtcfg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        try
        {
            var configured = new Dictionary<string, string>
            {
                ["OMI_TELEGRAM_BOT_TOKEN"] = "123456:TEST-TOKEN-NOT-REAL",
                ["OMI_TELEGRAM_ALLOWED_USER_ID"] = "4242",
            };
            using (var with = RuntimeComposition.Build(name => configured.GetValueOrDefault(name), directory, _ => { }))
            {
                Assert.NotNull(with.Telegram);
                Assert.NotNull(with.Parts.Memory);
            }

            using var without = RuntimeComposition.Build(_ => null, directory, _ => { });
            Assert.Null(without.Telegram);
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void The_launcher_reports_a_missing_runtime_without_throwing()
    {
        Assert.False(new ProcessRuntimeLauncher(Path.Combine(Path.GetTempPath(), "no-such-runtime.exe")).TryLaunch());
    }
}
