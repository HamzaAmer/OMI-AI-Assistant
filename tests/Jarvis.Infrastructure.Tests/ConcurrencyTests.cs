using Jarvis.Brain;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.Telegram;

namespace Jarvis.Infrastructure.Tests;

internal sealed class DelayLlm(int delayMs) : ILlmClient
{
    private int _inFlight;
    private int _max;
    public int Calls;

    public int MaxInFlight => Volatile.Read(ref _max);

    public async Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        if (SelectorStub.IsSelector(messages))
        {
            return SelectorStub.Answer;
        }

        var now = Interlocked.Increment(ref _inFlight);
        int seen;
        while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen)
        {
        }

        Interlocked.Increment(ref Calls);
        try
        {
            await Task.Delay(delayMs, cancellationToken);
            return new LlmResponse("ok", [], "t/model");
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}

public class SchedulerTests
{
    [Fact]
    public async Task Commands_are_accepted_at_once_and_a_slow_one_does_not_hold_up_the_others()
    {
        var scheduler = new CommandScheduler(4);
        var release = new TaskCompletionSource();
        var order = new List<string>();
        var gate = new object();

        var started = DateTime.UtcNow;
        var slow = scheduler.Submit(async _ => { await release.Task; lock (gate) { order.Add("A"); } });
        var fast = new[] { "B", "C", "D" }.Select(name => scheduler.Submit(_ => { lock (gate) { order.Add(name); } return Task.CompletedTask; })).ToArray();
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1), "intake must not wait for execution");

        await Task.WhenAll(fast.Select(f => f.Completion)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(slow.Completion.IsCompleted);
        release.SetResult();
        await slow.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("A", order[^1]);
        Assert.Equal(["A", "B", "C", "D"], order.Order());
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task A_burst_of_fifty_commands_is_queued_and_the_active_count_never_exceeds_the_bound()
    {
        var scheduler = new CommandScheduler(4);
        var running = 0;
        var peak = 0;
        var done = 0;
        var handles = Enumerable.Range(0, 50).Select(_ => scheduler.Submit(async ct =>
        {
            var now = Interlocked.Increment(ref running);
            int seen;
            while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen)
            {
            }

            await Task.Delay(15, ct);
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref done);
        })).ToArray();

        Assert.True(scheduler.Queued + scheduler.Active > 0);
        await Task.WhenAll(handles.Select(h => h.Completion)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(50, done);
        Assert.InRange(peak, 1, 4);
        Assert.InRange(scheduler.MaxObservedActive, 1, 4);
        Assert.Equal(0, scheduler.Active);
        Assert.Equal(0, scheduler.Queued);
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task A_failing_command_does_not_poison_the_scheduler_or_the_others()
    {
        var scheduler = new CommandScheduler(2);
        var ok = 0;
        var bad = scheduler.Submit(_ => throw new InvalidOperationException("boom"));
        var good = Enumerable.Range(0, 5).Select(_ => scheduler.Submit(_ => { Interlocked.Increment(ref ok); return Task.CompletedTask; })).ToArray();
        await Task.WhenAll(good.Select(g => g.Completion).Append(bad.Completion)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(5, ok);
        Assert.Equal(0, scheduler.Active);
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task A_command_waiting_for_the_owner_gives_its_slot_back_so_others_still_run()
    {
        var scheduler = new CommandScheduler(1);
        var decision = new TaskCompletionSource<bool>();
        var events = new List<string>();
        var gate = new object();
        var waiting = scheduler.Submit(async _ =>
        {
            lock (gate) { events.Add("A asks"); }
            var approved = await CommandScheduler.ReleaseWhileWaiting(() => decision.Task);
            lock (gate) { events.Add("A resumes " + approved); }
        });
        while (scheduler.Active > 0 || events.Count == 0)
        {
            await Task.Delay(5);
        }

        // With only one slot, B and C can run only because A gave its slot back while it waits.
        var others = new[] { "B", "C" }.Select(n => scheduler.Submit(_ => { lock (gate) { events.Add(n); } return Task.CompletedTask; })).ToArray();
        await Task.WhenAll(others.Select(o => o.Completion)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(waiting.Completion.IsCompleted);

        decision.SetResult(true);
        await waiting.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["A asks", "B", "C", "A resumes True"], events);
        Assert.InRange(scheduler.MaxObservedActive, 1, 1);
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task Cancelling_one_command_and_shutting_down_are_clean()
    {
        var scheduler = new CommandScheduler(2);
        var cancelled = scheduler.Submit(async ct => await Task.Delay(Timeout.Infinite, ct));
        var other = scheduler.Submit(async ct => await Task.Delay(Timeout.Infinite, ct));
        var queued = Enumerable.Range(0, 5).Select(_ => scheduler.Submit(async ct => await Task.Delay(Timeout.Infinite, ct))).ToArray();
        await Task.Delay(50);

        cancelled.Cancel();
        await cancelled.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(other.Completion.IsCompleted);

        await scheduler.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Task.WhenAll(queued.Select(q => q.Completion).Append(other.Completion)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, scheduler.Active);
    }

    [Fact]
    public async Task Provider_calls_are_bounded_separately_and_a_failed_call_frees_its_place()
    {
        var inner = new DelayLlm(30);
        var bounded = new BoundedLlmClient(inner, 2);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => bounded.CompleteAsync([], [], default)));
        Assert.Equal(12, inner.Calls);
        Assert.InRange(inner.MaxInFlight, 1, 2);

        var failing = new BoundedLlmClient(new ThrowingLlm(), 1);
        for (var i = 0; i < 3; i++)
        {
            await Assert.ThrowsAsync<LlmException>(() => failing.CompleteAsync([], [], default));
        }
    }

    private sealed class ThrowingLlm : ILlmClient
    {
        public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default) =>
            throw new LlmException("rate limited");
    }

    [Fact]
    public async Task Keyed_locks_serialize_the_same_key_and_never_hold_different_keys_up()
    {
        var locks = new ResourceLocks();
        var inside = 0;
        var peakSame = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var turn = await locks.AcquireAsync("app:spotify", default);
            var now = Interlocked.Increment(ref inside);
            peakSame = Math.Max(peakSame, now);
            await Task.Delay(10);
            Interlocked.Decrement(ref inside);
        }));
        Assert.Equal(1, peakSame);

        using var a = await locks.AcquireAsync("app:spotify", default);
        using var b = await locks.AcquireAsync("app:discord", default).WaitAsync(TimeSpan.FromSeconds(2));
        var blocked = locks.AcquireAsync("app:spotify", default);
        await Task.Delay(50);
        Assert.False(blocked.IsCompleted);
        a.Dispose();
        using var c = await blocked.WaitAsync(TimeSpan.FromSeconds(2));
    }
}

public class BrainConcurrencyTests
{
    private sealed class GatedLlm : ILlmClient
    {
        public readonly TaskCompletionSource Release = new();
        public readonly List<IReadOnlyList<ChatMessage>> Inputs = [];

        public async Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
        {
            if (SelectorStub.IsSelector(messages))
            {
                return SelectorStub.Answer;
            }

            var last = messages.Last(m => m.Role == ChatRole.User).Content!;
            lock (Inputs) { Inputs.Add(messages); }
            if (last == "slow")
            {
                await Release.Task;
            }

            return new LlmResponse("answer to " + last, [], "t/model");
        }
    }

    [Fact]
    public async Task Concurrent_requests_keep_their_own_messages_and_join_the_conversation_as_whole_blocks()
    {
        var rig = new DesktopRig();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var llm = new GatedLlm();
        var brain = new BrainService(llm, h.Registry, new AutoGate(false));

        var slow = brain.RespondAsync("slow");
        while (llm.Inputs.Count == 0)
        {
            await Task.Delay(5);
        }

        var quick = await brain.RespondAsync("quick");
        Assert.Equal("answer to quick", quick.Text);
        Assert.False(slow.IsCompleted);

        // The second request knew another one was in progress, and did not see the other's half-finished messages.
        var secondInput = llm.Inputs[1];
        Assert.Contains(secondInput, m => m.Role == ChatRole.System && m.Content!.Contains("\"slow\""));
        Assert.DoesNotContain(secondInput, m => m.Role == ChatRole.Assistant && m.Content == "answer to slow");

        llm.Release.SetResult();
        await slow;
        var history = brain.History.Skip(1).Select(m => m.Content!).ToArray();
        Assert.Equal(["quick", "answer to quick", "slow", "answer to slow"], history);
    }

    [Fact]
    public async Task Each_request_has_its_own_identity_in_its_approvals_and_an_answer_to_one_never_authorizes_another()
    {
        var rig = new DesktopRig();
        var native = rig.Add("Spotify Premium", "Spotify");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new ManualGate();
        var close = Flow.Call("close_application", "{\"target\":\"Spotify\"}");
        var a = new BrainService(new ScriptLlm(close, Flow.Say("done a")), h.Registry, gate).RespondAsync("close a");
        var b = new BrainService(new ScriptLlm(close, Flow.Say("done b")), h.Registry, gate).RespondAsync("close b");
        await gate.WaitForAsync(2);

        Assert.Equal(2, gate.Requests.Select(r => r.CommandId).Distinct().Count());
        Assert.Equal(2, gate.Requests.Select(r => r.Fingerprint).Distinct().Count() + 1);

        // Deny the second request, approve the first: only the first closes anything.
        gate.Decide(gate.Requests[1], approved: false);
        await b;
        Assert.True(rig.Windows.Exists(native.Handle));
        gate.Decide(gate.Requests[0], approved: true);
        await a;
        Assert.False(rig.Windows.Exists(native.Handle));
        Assert.Single(rig.Windows.Log, l => l.StartsWith("close"));
    }

    private sealed class ManualGate : IApprovalGate
    {
        private readonly Dictionary<ApprovalRequest, TaskCompletionSource<bool>> _waiters = [];
        public readonly List<ApprovalRequest> Requests = [];

        public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_waiters) { _waiters[request] = waiter; Requests.Add(request); }
            var approved = await waiter.Task;
            return new ApprovalDecision(request.CallId, request.Fingerprint, approved, Guid.NewGuid().ToString("N"));
        }

        public async Task WaitForAsync(int count)
        {
            for (var i = 0; i < 500 && Requests.Count < count; i++)
            {
                await Task.Delay(10);
            }
        }

        public void Decide(ApprovalRequest request, bool approved)
        {
            lock (_waiters) { _waiters[request].SetResult(approved); }
        }
    }
}

public class ConcurrentCommandTests
{
    private static BrainService Command(Harness h, IApprovalGate gate, string tool, string args) =>
        new(new ScriptLlm(Flow.Call(tool, args), Flow.Say("done")), h.Registry, gate);

    [Fact]
    public async Task Two_changes_to_the_same_application_take_turns()
    {
        var rig = new DesktopRig();
        rig.Windows.OperationDelayMs = 150;
        rig.Add("Spotify Premium", "Spotify");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var scheduler = new CommandScheduler(4);
        var gate = new AutoGate(false);

        var handles = new[] { "maximize_window", "minimize_window", "restore_window" }
            .Select(tool => scheduler.Submit(ct => Command(h, gate, tool, "{\"target\":\"Spotify\"}").RespondAsync("go", ct))).ToArray();
        await Task.WhenAll(handles.Select(x => x.Completion)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, rig.Windows.MaxOverlapSameWindow);
        Assert.Equal(3, rig.Windows.Log.Count);
        Assert.Equal(3, h.Scalars("SELECT json_extract(json, '$.state') FROM tasks").Count(s => s == "SUCCEEDED"));
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task Changes_to_different_applications_run_at_the_same_time()
    {
        var rig = new DesktopRig();
        rig.Windows.OperationDelayMs = 1500;
        rig.Add("Spotify Premium", "Spotify");
        rig.Add("Untitled - Notepad", "notepad");
        rig.Add("Calculator", "CalculatorApp");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var scheduler = new CommandScheduler(4);
        var gate = new AutoGate(false);

        var handles = new[] { "Spotify", "Notepad", "Calculator" }
            .Select(app => scheduler.Submit(ct => Command(h, gate, "maximize_window", $"{{\"target\":\"{app}\"}}").RespondAsync("go", ct))).ToArray();
        await Task.WhenAll(handles.Select(x => x.Completion)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(rig.Windows.MaxOverlapAll >= 2, $"expected overlap, saw {rig.Windows.MaxOverlapAll}");
        Assert.Equal(1, rig.Windows.MaxOverlapSameWindow);
        Assert.Equal(3, h.Scalars("SELECT json_extract(json, '$.state') FROM tasks").Count(s => s == "SUCCEEDED"));
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task A_follow_up_that_needs_an_application_still_being_opened_waits_for_it_instead_of_failing()
    {
        var rig = new DesktopRig();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var started = new ManualResetEventSlim();
        var proceed = new ManualResetEventSlim();
        rig.Processes.OnStart = () =>
        {
            started.Set();
            proceed.Wait(TimeSpan.FromSeconds(20));
            rig.Add("Spotify Premium", "Spotify");
        };
        var scheduler = new CommandScheduler(4);
        var gate = new AutoGate(false);

        var open = scheduler.Submit(ct => Command(h, gate, "open_application", "{\"name\":\"Spotify\"}").RespondAsync("افتح Spotify", ct));
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        var maximize = scheduler.Submit(ct => Command(h, gate, "maximize_window", "{\"target\":\"Spotify\"}").RespondAsync("كبره", ct));
        await Task.Delay(200);
        Assert.False(maximize.Completion.IsCompleted);

        proceed.Set();
        await Task.WhenAll(open.Completion, maximize.Completion).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(rig.Windows.Log, l => l.StartsWith("maximize"));
        Assert.Equal(0, gate.Asked);
        Assert.Equal("OpenInstalledApplication,MaximizeWindow", Flow.Capabilities(h));
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task A_started_application_is_ready_when_a_window_of_a_new_process_appears_even_under_another_name()
    {
        var rig = new DesktopRig();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        rig.Processes.OnStart = () => rig.Add("Localized Window Title", "someprocess");
        var (brain, _) = await Flow.Do(h, false, "open_application", "{\"name\":\"Spotify\"}");
        Assert.Contains("\"windowReady\":true", Flow.Last(brain));

        var rig2 = new DesktopRig();
        using var h2 = new Harness(rig2.Processes, desktop: rig2.Desktop);
        var (nothing, _) = await Flow.Do(h2, false, "open_application", "{\"name\":\"Spotify\"}");
        Assert.Contains("\"windowReady\":false", Flow.Last(nothing));
    }

    [Fact]
    public async Task A_pending_close_approval_does_not_stop_other_commands_even_with_one_slot_and_then_runs_exactly_once()
    {
        var rig = new DesktopRig();
        var calculator = rig.Add("Calculator", "CalculatorApp");
        rig.Add("Untitled - Notepad", "notepad");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var scheduler = new CommandScheduler(1);
        var manual = new ManualApproval();
        var gate = new SlotReleasingApprovalGate(manual);

        var close = scheduler.Submit(ct => Command(h, gate, "close_application", "{\"target\":\"Calculator\"}").RespondAsync("سكر الحاسبة", ct));
        await manual.WaitForAsync();
        var others = new[] { "maximize_window", "minimize_window" }
            .Select(tool => scheduler.Submit(ct => Command(h, new AutoGate(false), tool, "{\"target\":\"Notepad\"}").RespondAsync("go", ct))).ToArray();
        await Task.WhenAll(others.Select(o => o.Completion)).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(close.Completion.IsCompleted);
        Assert.True(rig.Windows.Exists(calculator.Handle));
        Assert.Equal(2, rig.Windows.Log.Count);

        manual.Approve();
        await close.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(rig.Windows.Exists(calculator.Handle));
        Assert.Single(rig.Windows.Log, l => l.StartsWith("close"));
        Assert.InRange(scheduler.MaxObservedActive, 1, 1);
        await scheduler.StopAsync();
    }

    private sealed class ManualApproval : IApprovalGate
    {
        private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _asked = new();

        public Task WaitForAsync() => _asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Approve() => _decision.SetResult(true);

        public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            _asked.TrySetResult();
            var approved = await _decision.Task;
            return new ApprovalDecision(request.CallId, request.Fingerprint, approved, "approval-1");
        }
    }

    [Fact]
    public async Task One_failing_command_does_not_affect_the_others_and_each_result_is_its_own()
    {
        var rig = new DesktopRig();
        rig.Add("Spotify Premium", "Spotify");
        rig.Add("Untitled - Notepad", "notepad");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var scheduler = new CommandScheduler(4);
        var results = new Dictionary<string, string>();
        var tasks = new[] { ("A", "Nonexistent"), ("B", "Spotify"), ("C", "Notepad") }.Select(item => scheduler.Submit(async ct =>
        {
            var brain = Command(h, new AutoGate(false), "maximize_window", $"{{\"target\":\"{item.Item2}\"}}");
            await brain.RespondAsync("go " + item.Item1, ct);
            lock (results) { results[item.Item1] = Flow.Last(brain); }
        })).ToArray();
        await Task.WhenAll(tasks.Select(t => t.Completion)).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains("error", results["A"]);
        Assert.Contains("success", results["B"]);
        Assert.Contains("success", results["C"]);
        await scheduler.StopAsync();
    }
}

public class TelegramConcurrencyTests
{
    [Fact]
    public async Task A_burst_of_messages_is_accepted_at_once_and_no_busy_message_is_ever_sent()
    {
        var scheduler = new CommandScheduler(4);
        var llm = new DelayLlm(40);
        using var rig = new TelegramRig(new BoundedLlmClient(llm, 2), scheduler: scheduler);

        var started = DateTime.UtcNow;
        var all = Enumerable.Range(0, 40).Select(i => rig.Transport.HandleAsync(TelegramRig.Text("message " + i), default)).ToArray();
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
        Assert.True(scheduler.Queued + scheduler.Active > 0, "commands must be accepted and queued, not finished inline");

        await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(40, rig.Api.Messages.Count(m => m.Text == "ok"));
        Assert.DoesNotContain(rig.Api.Messages, m => m.Text.Contains("busy", StringComparison.OrdinalIgnoreCase));
        Assert.InRange(scheduler.MaxObservedActive, 1, 4);
        Assert.InRange(llm.MaxInFlight, 1, 2);
        Assert.Equal(40, llm.Calls);
    }

    [Fact]
    public async Task While_one_approval_is_pending_other_requests_are_answered_and_an_expired_approval_affects_only_itself()
    {
        var open = TelegramRig.Call("terminate_process", "{\"name\":\"notepad\"}");
        using var rig = new TelegramRig(new CountingLlm(open, TelegramRig.Call("get_system_status", "{}"), TelegramRig.Say("status one"), TelegramRig.Call("get_system_status", "{}"), TelegramRig.Say("status two")));
        using var cancel = new CancellationTokenSource();
        var pending = rig.Transport.HandleAsync(TelegramRig.Text("close notepad"), cancel.Token);
        var request = await rig.Api.WaitForButtonsAsync();

        await rig.Transport.HandleAsync(TelegramRig.Text("how is my pc"), default).WaitAsync(TimeSpan.FromSeconds(10));
        rig.Time.Advance(TimeSpan.FromMinutes(11));
        await rig.Transport.HandleAsync(TelegramRig.Text("and now?"), default).WaitAsync(TimeSpan.FromSeconds(10));
        await rig.Transport.HandleAsync(TelegramRig.Press(request.Buttons![0].Data), default);

        Assert.Contains(rig.Api.Messages, m => m.Text == "status one");
        Assert.Contains(rig.Api.Messages, m => m.Text == "status two");
        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.Equal(["Expired"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task Shutdown_cancels_waiting_commands_cleanly_and_the_durable_approval_stays_pending()
    {
        var scheduler = new CommandScheduler(2);
        using var rig = new TelegramRig(new CountingLlm(TelegramRig.Call("terminate_process", "{\"name\":\"notepad\"}"), TelegramRig.Say("never")), scheduler: scheduler);
        using var stop = new CancellationTokenSource();
        var running = rig.Transport.RunAsync(stop.Token);
        var turn = rig.Transport.HandleAsync(TelegramRig.Text("close notepad"), stop.Token);
        await rig.Api.WaitForButtonsAsync();

        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);

        Assert.Equal(["Pending"], rig.Harness.Scalars("SELECT state FROM pending_approvals"));
        Assert.Empty(rig.Harness.Processes.Terminated);
        Assert.Empty(rig.Harness.AuditLines);
        Assert.Equal(0, scheduler.Active);
    }
}
