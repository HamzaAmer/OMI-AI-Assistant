using System.Collections.Concurrent;
using System.Threading.Channels;
using Omi.Brain;
using Omi.Infrastructure.Computer;
using Omi.Ipc;
using Omi.Memory;
using Omi.Shell;

namespace Omi.Runtime;

/// <summary>
/// The pieces of the one authoritative OMI runtime that a client can reach. Everything here is owned by the runtime process; a
/// client only ever sees it through <see cref="RuntimeIpcService"/>.
/// </summary>
public sealed class RuntimeParts
{
    public required BrainService Brain { get; init; }

    /// <summary>The durable scheduler (reminders and scheduled commands). Owned by the runtime, never by a client.</summary>
    public Omi.Scheduling.SchedulerService? Schedules { get; init; }

    /// <summary>The personal agent (projects, goals, follow-ups, focus). Owned by the runtime; clients read and ask for a few actions.</summary>
    public Omi.Intelligence.PersonalAgent? Agent { get; init; }

    /// <summary>The agent runtime (durable multi-step runs). Owned by the runtime; clients list and steer them.</summary>
    public Omi.Agents.AgentRuntime? Tasks { get; init; }

    public required CommandScheduler Scheduler { get; init; }

    public required IApprovalAuthority Authority { get; init; }

    public PersonalMemory? Memory { get; init; }

    public IStatusSource? Status { get; init; }

    public IAppSource? Apps { get; init; }

    public ProgressBoard? Progress { get; init; }

    /// <summary>Runs one low-risk registry tool for the client's quick actions (focus, minimize, maximize, open folder).</summary>
    public Func<string, string, CancellationToken, Task<ToolResult>>? RunQuickTool { get; init; }
}

/// <summary>Carries which client request started the command being handled, so the first lifecycle event can be matched to it.</summary>
internal static class RuntimeCorrelation
{
    public static readonly AsyncLocal<string?> Current = new();
}

/// <summary>What the IPC service needs from the voice runtime: to pass a client's voice control on. The voice runtime itself lives beside it.</summary>
public interface IVoiceHost
{
    void Command(string action, string? value);
}

/// <summary>
/// Serves the Desktop (and any future local client) over the runtime's pipe. It owns no logic of its own: requests are handed to the
/// same Brain, scheduler, approval authority and memory service the Telegram transport uses, and the Brain's lifecycle is mirrored as
/// events. A client that connects late is brought up to date by replaying the recent activity, so it sees the same state.
/// </summary>
public sealed class RuntimeIpcService : IBrainObserver, IDisposable
{
    private const int MaxRememberedCommands = 30;
    private const int MaxLoggedEvents = 600;
    private const int MaxQueuedPerClient = 4000;

    private readonly RuntimeParts _parts;
    private readonly IMemoryPanel? _memory;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly List<ServerClient> _clients = [];
    private readonly List<(string? CommandId, IpcEnvelope Envelope)> _events = [];
    private readonly List<string> _remembered = [];
    private readonly Dictionary<string, string> _approvalCommand = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _correlations = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _started;
    private readonly Timer _progressTimer;
    private readonly HashSet<string> _voiceCommands = new(StringComparer.Ordinal);
    private IVoiceHost? _voice;
    private VoiceDto? _voiceState;
    private string _telegram = TelegramStatus.NotConfigured.ToString();
    private string _provider = AiAvailability.Available.ToString();
    private IReadOnlyList<ProgressItemDto> _lastProgress = [];

    public RuntimeIpcService(RuntimeParts parts, Action<string>? log = null, TimeProvider? time = null)
    {
        _parts = parts;
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
        _started = _time.GetUtcNow();
        if (parts.Memory is { } memory)
        {
            _memory = new LocalMemoryPanel(memory);
            _memory.Changed += OnMemoryChanged;
        }

        parts.Brain.Observer = this;
        if (parts.Schedules is { } schedules)
        {
            schedules.Changed += OnScheduleEvent;
        }

        if (parts.Agent is { } agent)
        {
            agent.Changed += OnAgentEvent;
        }

        if (parts.Tasks is { } tasks)
        {
            tasks.Changed += OnRunsChanged;
        }

        parts.Authority.Raised += OnApprovalRaised;
        parts.Authority.Resolved += OnApprovalResolved;
        _progressTimer = new Timer(_ => PublishProgress(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>The owner asked the runtime to stop (from a client). The host decides how to shut down.</summary>
    public event Action? ShutdownRequested;

    public int ClientCount
    {
        get
        {
            lock (_gate)
            {
                return _clients.Count;
            }
        }
    }

    public HealthDto Health()
    {
        lock (_gate)
        {
            return new HealthDto(
                true,
                (long)(_time.GetUtcNow() - _started).TotalSeconds,
                _telegram,
                _parts.Memory is not null,
                true,
                _provider,
                _pendingApprovals.Count,
                _running.Count,
                _clients.Count,
                IpcProtocol.Version);
        }
    }

    // ------------------------------------------------------------------ status the runtime learns from its own parts

    public void SetTelegram(TelegramStatus status)
    {
        lock (_gate)
        {
            _telegram = status.ToString();
        }

        _log("telegram: " + status);
        Publish(IpcEnvelope.Create(Msg.EvTelegram, new TelegramEvent(status.ToString())));
        PublishHealth();
    }

    /// <summary>One sanitized provider-failover diagnostic line (names and failure classes only, never keys or text).</summary>
    public void NoteProviderLine(string line)
    {
        var next = line.Contains("answered by none", StringComparison.OrdinalIgnoreCase) ? AiAvailability.Unavailable
            : line.Contains("->", StringComparison.Ordinal) || line.Contains("resting", StringComparison.OrdinalIgnoreCase) ? AiAvailability.Degraded
            : line.Contains("ok;", StringComparison.OrdinalIgnoreCase) ? AiAvailability.Available
            : (AiAvailability?)null;
        if (next is { } state)
        {
            bool changed;
            lock (_gate)
            {
                changed = _provider != state.ToString();
                _provider = state.ToString();
            }

            if (changed)
            {
                _log("providers: " + state);
            }
        }

        // The sanitized line (provider, category, numeric status, fallback, time) is kept in the runtime log so a failure can be read later.
        _log("provider: " + (line.Length > 200 ? line[..200] : line));
        Publish(IpcEnvelope.Create(Msg.EvProvider, new ProviderEvent(line)));
        PublishHealth();
    }

    public void AnnounceShutdown() => Publish(IpcEnvelope.Create(Msg.EvShutdown));

    // ------------------------------------------------------------------ voice (a transport of this runtime, not of any client)

    /// <summary>Connects the voice runtime: a client's voice controls reach it, and its state is shown to every client, now and later.</summary>
    public void AttachVoice(IVoiceHost host)
    {
        lock (_gate)
        {
            _voice = host;
        }
    }

    public void PublishVoice(VoiceDto state)
    {
        lock (_gate)
        {
            _voiceState = state;
        }

        Publish(IpcEnvelope.Create(Msg.EvVoice, state));
    }

    /// <summary>True for a command that came from the owner's voice (so an approval raised by it may be asked aloud).</summary>
    public bool IsVoiceCommand(string commandId)
    {
        lock (_gate)
        {
            return _voiceCommands.Contains(commandId);
        }
    }

    /// <summary>
    /// Runs one spoken command through the SAME scheduler, Brain, local-first router and approvals as a typed one. It waits in the
    /// scheduler like any command; the voice runtime holds no worker while it waits. Clients see it as a command with origin "voice".
    /// </summary>
    public Task<BrainReply> RunVoiceTurnAsync(string text, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<BrainReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var correlation = "voice-" + Guid.NewGuid().ToString("N")[..12];
        _ = _parts.Scheduler.Submit(async token =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
            using var origin = CommandOrigin.Begin(CommandOrigin.Voice);
            RuntimeCorrelation.Current.Value = correlation;
            try
            {
                completion.TrySetResult(await _parts.Brain.RespondAsync(text, linked.Token));
            }
            catch (OperationCanceledException)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception failure)
            {
                _log("voice command failed: " + failure.GetType().Name);
                completion.TrySetResult(new BrainReply("The runtime could not complete that command.", false, true, null, 0) { Route = "error" });
            }
        });
        return completion.Task;
    }

    // ------------------------------------------------------------------ connections

    public async Task HandleConnectionAsync(IpcChannel channel, CancellationToken cancellationToken)
    {
        IpcEnvelope? hello;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            hello = await channel.ReceiveAsync(timeout.Token);
        }

        if (hello is null || hello.Type != Msg.Hello)
        {
            return;
        }

        var body = hello.Read<HelloBody>();
        if (hello.V != IpcProtocol.Version || body is null || body.Protocol != IpcProtocol.Version)
        {
            _log($"client refused: protocol {body?.Protocol.ToString() ?? "?"} (this runtime speaks {IpcProtocol.Version})");
            await channel.SendAsync(
                IpcEnvelope.Create(Msg.Reply, new HelloReply(false, IpcProtocol.Version, IpcProtocol.VersionMismatchMessage, null), hello.Id),
                cancellationToken);
            return;
        }

        var client = new ServerClient(channel);
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        client.Writer = Task.Run(() => WriteLoopAsync(client, closed.Token));
        lock (_gate)
        {
            client.Enqueue(IpcEnvelope.Create(Msg.Reply, new HelloReply(true, IpcProtocol.Version, null, HealthLocked()), hello.Id));
            client.Enqueue(IpcEnvelope.Create(Msg.EvTelegram, new TelegramEvent(_telegram)));
            client.Enqueue(IpcEnvelope.Create(Msg.EvProvider, new ProviderEvent(_provider == nameof(AiAvailability.Unavailable) ? "answered by none" : _provider == nameof(AiAvailability.Degraded) ? "degraded ->" : "ok;")));
            if (_memory is not null)
            {
                client.Enqueue(IpcEnvelope.Create(Msg.EvMemoryChanged, new MemoryChangedEvent(MemoryRows())));
            }

            if (_parts.Schedules is not null)
            {
                client.Enqueue(IpcEnvelope.Create(Msg.EvSchedules, ScheduleList()));
            }

            if (_parts.Agent is not null)
            {
                client.Enqueue(IpcEnvelope.Create(Msg.EvAgent, AgentSnapshot()));
            }

            if (_parts.Tasks is not null)
            {
                client.Enqueue(IpcEnvelope.Create(Msg.EvRuns, RunList()));
            }

            if (_voiceState is { } voiceState)
            {
                client.Enqueue(IpcEnvelope.Create(Msg.EvVoice, voiceState));
            }

            client.Enqueue(IpcEnvelope.Create(Msg.EvReplayBegin));
            foreach (var (_, envelope) in _events)
            {
                client.Enqueue(envelope);
            }

            client.Enqueue(IpcEnvelope.Create(Msg.EvReplayEnd));
            _clients.Add(client);
        }

        _log("client connected: " + (body.Client.Length > 40 ? body.Client[..40] : body.Client));
        PublishHealth();
        try
        {
            while (await channel.ReceiveAsync(cancellationToken) is { } message)
            {
                if (message.V != IpcProtocol.Version)
                {
                    _log("client dropped: message with a different protocol version");
                    break;
                }

                var request = message;
                _ = Task.Run(() => DispatchAsync(client, request, cancellationToken), cancellationToken);
            }
        }
        finally
        {
            lock (_gate)
            {
                _clients.Remove(client);
            }

            client.Queue.Writer.TryComplete();
            await closed.CancelAsync();
            try
            {
                await client.Writer.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
            {
                // The writer ends with the connection.
            }

            _log("client disconnected");
            PublishHealth();
        }
    }

    // Health() takes the gate; the connection handshake already holds it.
    private HealthDto HealthLocked() => new(
        true,
        (long)(_time.GetUtcNow() - _started).TotalSeconds,
        _telegram,
        _parts.Memory is not null,
        true,
        _provider,
        _pendingApprovals.Count,
        _running.Count,
        _clients.Count + 1,
        IpcProtocol.Version);

    private static async Task WriteLoopAsync(ServerClient client, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var envelope in client.Queue.Reader.ReadAllAsync(cancellationToken))
            {
                await client.Channel.SendAsync(envelope, cancellationToken);
                Interlocked.Decrement(ref client.Backlog);
            }
        }
        catch (Exception failure) when (failure is IOException or IpcProtocolException or OperationCanceledException or ObjectDisposedException)
        {
            client.Queue.Writer.TryComplete();
        }
    }

    // ------------------------------------------------------------------ requests

    private async Task DispatchAsync(ServerClient client, IpcEnvelope request, CancellationToken cancellationToken)
    {
        void Reply(object body) => client.Enqueue(IpcEnvelope.Create(Msg.Reply, body, request.Id));
        try
        {
            switch (request.Type)
            {
                case Msg.Ping:
                    Reply(Health());
                    break;
                case Msg.Chat when request.Read<ChatBody>() is { } chat:
                    Run(client, request.Id, chat.Correlation, token => _parts.Brain.RespondAsync(chat.Text, token));
                    break;
                case Msg.Invoke when request.Read<InvokeBody>() is { } invoke:
                    Run(client, request.Id, invoke.Correlation, token => _parts.Brain.InvokeToolAsync(invoke.Label, invoke.Tool, invoke.ArgumentsJson, token));
                    break;
                case Msg.Cancel when request.Read<CancelBody>() is { } cancel:
                    if (_correlations.TryGetValue(cancel.Correlation, out var source))
                    {
                        await source.CancelAsync();
                    }

                    Reply(new AckReply(true));
                    break;
                case Msg.Approve when request.Read<ApproveBody>() is { } decision:
                    Reply(new AckReply(_parts.Authority.Decide(decision.Id, decision.Approve)));
                    break;
                case Msg.Status when request.Read<StatusBody>() is { } status && _parts.Status is not null:
                    Reply(await _parts.Status.ReadAsync(status.Full, cancellationToken));
                    break;
                case Msg.Apps:
                    Reply(_parts.Apps?.Read() ?? []);
                    break;
                case Msg.Quick when request.Read<QuickBody>() is { } quick && _parts.RunQuickTool is not null:
                    var result = await _parts.RunQuickTool(quick.Tool, quick.ArgumentsJson, cancellationToken);
                    Reply(new AckReply(result.Success));
                    break;
                case Msg.MemoryItems when _memory is not null:
                    Reply(MemoryRows());
                    break;
                case Msg.MemoryPrepare when request.Read<MemoryPrepareBody>() is { } prepare && _memory is not null:
                    Reply(prepare.Json.Length > MemoryImportParser.MaxFileCharacters
                        ? MemoryImportPreview.Failed(prepare.FileName, "The file is too large for a memory profile.")
                        : _memory.Prepare(prepare.FileName, prepare.Json));
                    break;
                case Msg.MemoryDiscard when request.Read<TokenBody>() is { } token && _memory is not null:
                    _memory.Discard(token.Token);
                    Reply(new AckReply(true));
                    break;
                case Msg.MemoryForget when request.Read<ForgetBody>() is { } forget && _memory is not null
                    && Enum.TryParse<MemoryCategory>(forget.Category, true, out var category):
                    _memory.Forget(category, forget.Key);
                    Reply(new AckReply(true));
                    break;
                case Msg.Schedules when _parts.Schedules is not null:
                    Reply(ScheduleList());
                    break;
                case Msg.ScheduleAct when request.Read<ScheduleActionBody>() is { } act && _parts.Schedules is { } schedules:
                    Reply(new AckReply(ActOnSchedule(schedules, act)));
                    break;
                case Msg.Runs when _parts.Tasks is not null:
                    Reply(RunList());
                    break;
                case Msg.RunAct when request.Read<RunActionBody>() is { } runAct && _parts.Tasks is { } tasks:
                    Reply(new AckReply(ActOnRun(tasks, runAct)));
                    break;
                case Msg.Agent when _parts.Agent is not null:
                    Reply(AgentSnapshot());
                    break;
                case Msg.AgentFocus when request.Read<AgentNameBody>() is { } focus && _parts.Agent is { } focusAgent:
                    Reply(ToDto(focusAgent.Execute(new Omi.Intelligence.AgentCommand(
                        string.IsNullOrWhiteSpace(focus.Name) ? "focus_clear" : "focus_set", focus.Name))));
                    break;
                case Msg.AgentLoopResolve when request.Read<AgentRefBody>() is { } loop && _parts.Agent is { } loopAgent:
                    Reply(ToDto(loopAgent.Execute(new Omi.Intelligence.AgentCommand("loop_resolve", Ref: loop.Ref))));
                    break;
                case Msg.AgentBrief when _parts.Agent is { } briefAgent:
                    Reply(ToDto(briefAgent.Brief()));
                    break;
                case Msg.VoiceCommand when request.Read<VoiceCommandBody>() is { } voice:
                    {
                        IVoiceHost? host;
                        lock (_gate)
                        {
                            host = _voice;
                        }

                        if (host is null)
                        {
                            Reply(new AckReply(false, "Voice is not available in this runtime."));
                            break;
                        }

                        host.Command(voice.Action, voice.Value);
                        Reply(new AckReply(true));
                        break;
                    }

                case Msg.Shutdown:
                    Reply(new AckReply(true));
                    _log("shutdown requested by a client");
                    ShutdownRequested?.Invoke();
                    break;
                default:
                    Reply(new AckReply(false, "That request is not available."));
                    break;
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            _log("request failed: " + failure.GetType().Name);
            Reply(new AckReply(false, "The runtime could not complete that request."));
        }
    }

    // A command from a client goes through the SAME scheduler, Brain and approvals as one from Telegram.
    private void Run(ServerClient client, string? requestId, string correlation, Func<CancellationToken, Task<BrainReply>> work)
    {
        var cancellation = new CancellationTokenSource();
        _correlations[correlation] = cancellation;
        _parts.Scheduler.Submit(async token =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation.Token);
            using var origin = CommandOrigin.Begin(CommandOrigin.Desktop);
            RuntimeCorrelation.Current.Value = correlation;
            ReplyDto reply;
            try
            {
                reply = ToDto(await work(linked.Token));
            }
            catch (OperationCanceledException)
            {
                reply = new ReplyDto(string.Empty, false, false, null, 0, "cancelled", null);
            }
            catch (Exception failure)
            {
                _log("command failed: " + failure.GetType().Name);
                reply = new ReplyDto("The runtime could not complete that command.", false, true, null, 0, "error", null);
            }
            finally
            {
                _correlations.TryRemove(correlation, out _);
                cancellation.Dispose();
            }

            client.Enqueue(IpcEnvelope.Create(Msg.Reply, reply, requestId));
        });
    }

    private static ReplyDto ToDto(BrainReply reply) =>
        new(reply.Text, reply.Halted, reply.Failed, reply.Model, reply.ToolCallsHandled, reply.Route, reply.LocalToolSucceeded);

    // ------------------------------------------------------------------ the Brain's lifecycle, mirrored

    void IBrainObserver.CommandStarted(string commandId, string text, string? origin)
    {
        lock (_gate)
        {
            _running.Add(commandId);
            if (string.Equals(origin, CommandOrigin.Voice, StringComparison.Ordinal))
            {
                _voiceCommands.Add(commandId);
                if (_voiceCommands.Count > 200)
                {
                    _voiceCommands.Clear();
                    _voiceCommands.Add(commandId);
                }
            }
        }

        Record(commandId, IpcEnvelope.Create(Msg.EvCommandStarted, new CommandStartedEvent(commandId, text, origin, RuntimeCorrelation.Current.Value)));
        PublishHealth();
    }

    void IBrainObserver.Thinking(string commandId) =>
        Record(commandId, IpcEnvelope.Create(Msg.EvThinking, new CommandIdEvent(commandId)));

    void IBrainObserver.ToolStarted(string commandId, string tool, string description, ToolSafety safety) =>
        Record(commandId, IpcEnvelope.Create(Msg.EvToolStarted, new ToolStartedEvent(commandId, tool, description, safety.ToString())));

    void IBrainObserver.ToolFinished(string commandId, string tool, string description, bool success, string content) =>
        Record(commandId, IpcEnvelope.Create(Msg.EvToolFinished, new ToolFinishedEvent(commandId, tool, description, success, content)));

    void IBrainObserver.CommandFinished(string commandId, BrainReply reply)
    {
        lock (_gate)
        {
            _running.Remove(commandId);
        }

        Record(commandId, IpcEnvelope.Create(Msg.EvCommandFinished, new CommandFinishedEvent(commandId, ToDto(reply))));
        PublishHealth();
    }

    private void OnApprovalRaised(ApprovalRaised raised)
    {
        lock (_gate)
        {
            _pendingApprovals.Add(raised.Id);
            _approvalCommand[raised.Id] = raised.CommandId ?? string.Empty;
        }

        Record(
            string.IsNullOrEmpty(raised.CommandId) ? null : raised.CommandId,
            IpcEnvelope.Create(Msg.EvApprovalRaised, new ApprovalRaisedEvent(raised.Id, raised.Summary, raised.CommandId ?? string.Empty, raised.ExpiresAt)));
        PublishHealth();
    }

    private void OnApprovalResolved(string id, ApprovalCardState state)
    {
        string? commandId = null;
        lock (_gate)
        {
            _pendingApprovals.Remove(id);
            if (_approvalCommand.Remove(id, out var known) && known.Length > 0)
            {
                commandId = known;
            }
        }

        Record(commandId, IpcEnvelope.Create(Msg.EvApprovalResolved, new ApprovalResolvedEvent(id, state.ToString())));
        PublishHealth();
    }

    private void OnMemoryChanged() =>
        Publish(IpcEnvelope.Create(Msg.EvMemoryChanged, new MemoryChangedEvent(MemoryRows())));

    private IReadOnlyList<MemoryRowDto> MemoryRows() =>
        _memory is null ? [] : [.. _memory.Items().Select(r => new MemoryRowDto(r.Category.ToString(), r.Key, r.Value))];

    private void PublishProgress()
    {
        try
        {
            if (_parts.Progress is null || ClientCount == 0)
            {
                return;
            }

            var items = _parts.Progress.Active()
                .Select(p => new ProgressItemDto(p.Id, p.Verb, p.CommandId, p.Percent, p.Text))
                .ToList();
            lock (_gate)
            {
                if (items.SequenceEqual(_lastProgress))
                {
                    return;
                }

                _lastProgress = items;
            }

            Publish(IpcEnvelope.Create(Msg.EvProgress, new ProgressEvent(items)));
        }
        catch (Exception)
        {
            // Progress is presentation: a failed read never matters.
        }
    }

    private void PublishHealth() => Publish(IpcEnvelope.Create(Msg.EvHealth, Health()));

    // ------------------------------------------------------------------ scheduling (the runtime owns it; clients list and act)

    private ScheduleListDto ScheduleList()
    {
        if (_parts.Schedules is not { } schedules)
        {
            return new ScheduleListDto([]);
        }

        var zone = schedules.Zone;
        var now = _time.GetUtcNow();
        var items = schedules.List(includeFinished: true).OrderBy(t => t.Status is Omi.Scheduling.ScheduleStatus.Active or Omi.Scheduling.ScheduleStatus.Paused ? 0 : 1)
            .ThenBy(t => t.NextOccurrenceUtc ?? DateTimeOffset.MaxValue).Take(40).Select(t =>
            {
                var last = schedules.History(t.Id, 1).FirstOrDefault();
                return new ScheduleDto(
                    t.Ref,
                    t.Title,
                    t.Action.ToString().ToLowerInvariant(),
                    t.Definition.Kind.ToString().ToLowerInvariant(),
                    t.Status.ToString(),
                    Omi.Scheduling.ScheduleResolver.DescribeWhen(t, Omi.Scheduling.Recurrence.ResolveZone(t.TimeZoneId), now, arabic: false),
                    t.NextOccurrenceUtc?.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                    last?.Status.ToString(),
                    last?.ScheduledForUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
            }).ToList();
        _ = zone;
        return new ScheduleListDto(items);
    }

    private RunListDto RunList() => _parts.Tasks is { } tasks
        ? new RunListDto([.. tasks.Summaries(activeOnly: false, 12).Select(s => new RunDto(
            s.Ref, s.Goal, s.Status.ToString(), s.Origin, s.StepsDone, s.StepsTotal, s.CurrentStep, s.Question, s.LastEvent, s.Result))])
        : new RunListDto([]);

    private void OnRunsChanged() => Publish(IpcEnvelope.Create(Msg.EvRuns, RunList()));

    // A client steers a run by its short number; the runtime decides whether the action applies. Starting one is a command, not an action here.
    private static bool ActOnRun(Omi.Agents.AgentRuntime tasks, RunActionBody act)
    {
        if (tasks.ByRef(act.Ref) is not { } run)
        {
            return false;
        }

        return act.Action switch
        {
            "pause" => tasks.Pause(run.Id),
            "resume" => tasks.Resume(run.Id),
            "cancel" => tasks.Cancel(run.Id),
            "answer" => act.Text is { Length: > 0 } text && tasks.Answer(run.Id, text),
            _ => false,
        };
    }

    private static bool ActOnSchedule(Omi.Scheduling.SchedulerService schedules, ScheduleActionBody act)
    {
        if (schedules.Find(act.Ref) is not { } task)
        {
            return false;
        }

        return act.Action switch
        {
            "pause" => schedules.Pause(task.Id) is not null,
            "resume" => schedules.Resume(task.Id) is not null,
            "cancel" => schedules.Cancel(task.Id) is not null,
            "run_now" => schedules.RunNow(task.Id) is not null,
            _ => false,
        };
    }

    private static AgentReplyDto ToDto(Omi.Intelligence.AgentReply reply) => new(reply.Ok, reply.English);

    private AgentSnapshotDto AgentSnapshot()
    {
        if (_parts.Agent is not { } agent)
        {
            return new AgentSnapshotDto(null, [], [], [], [], string.Empty);
        }

        var snapshot = agent.FullSnapshot();
        var focus = agent.Focus();
        var now = _time.GetUtcNow();
        return new AgentSnapshotDto(
            snapshot.FocusName,
            [.. snapshot.Projects.Select(p => new AgentItemDto(p.Ref, p.Name, p.Status.ToString(), p.Id == focus?.Id))],
            [.. snapshot.Goals.Select(g => new AgentItemDto(g.Ref, g.Title, g.TargetDate is { } d ? d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : g.Status.ToString(), g.Status == Omi.Intelligence.GoalStatus.Active))],
            [.. snapshot.Loops.Select(l => new AgentItemDto(l.Ref, l.Title, l.Status.ToString(), l.DueAt is { } due && due < now))],
            [.. snapshot.Upcoming.Select(u => new AgentItemDto(u.Ref, u.Title, u.WhenEnglish, false))],
            snapshot.Brief);
    }

    private void OnAgentEvent(Omi.Intelligence.AgentEvent e)
    {
        // Domain events only; scoring and relevance internals are never published.
        Publish(IpcEnvelope.Create(Msg.EvAgent, AgentSnapshot()));
    }

    /// <summary>
    /// The proactive notices that may be shown now (throttled and budgeted by the agent), recorded like any activity so a Desktop that
    /// connects later still sees them. Informational only: nothing here triggers an action.
    /// </summary>
    public IReadOnlyList<string> RaiseAgentNotices()
    {
        if (_parts.Agent is not { } agent)
        {
            return [];
        }

        var lines = new List<string>();
        if (agent.StartupNotice(arabic: false) is { } startup)
        {
            lines.Add(startup);
        }

        lines.AddRange(agent.Surface().Select(s => s.English));
        foreach (var line in lines)
        {
            RecordNotice(line);
        }

        return lines;
    }

    /// <summary>The local delivery sink of proactive notices: recorded like any activity, so a Desktop that connects later still sees it.</summary>
    public void RecordNotice(string text) =>
        Record(null, IpcEnvelope.Create(Msg.EvAgentNotice, new AgentNoticeEvent(text)));

    private void OnScheduleEvent(Omi.Scheduling.ScheduleEvent e)
    {
        // Domain events only (created, paused, due, delivered, failed ...): never a timer tick.
        Record(null, IpcEnvelope.Create(Msg.EvScheduleEvent, new ScheduleEventDto(e.Kind.ToString(), e.Ref, e.Title, e.Detail, e.Late)));
        Publish(IpcEnvelope.Create(Msg.EvSchedules, ScheduleList()));
    }

    /// <summary>The local delivery sink of reminders: recorded like any activity, so a Desktop that connects later still sees it.</summary>
    public void RecordReminder(ReminderNotice notice) =>
        Record(null, IpcEnvelope.Create(Msg.EvReminder, new ReminderEvent(notice.OccurrenceId, notice.Ref, notice.Title, notice.Late, notice.ScheduledForUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture))));

    // Command-scoped events are kept (bounded) so a client that connects later sees the same recent activity.
    private void Record(string? commandId, IpcEnvelope envelope)
    {
        lock (_gate)
        {
            if (envelope.Type == Msg.EvCommandStarted && commandId is not null)
            {
                _remembered.Add(commandId);
                while (_remembered.Count > MaxRememberedCommands)
                {
                    var old = _remembered[0];
                    _remembered.RemoveAt(0);
                    _events.RemoveAll(e => e.CommandId == old);
                }
            }

            _events.Add((commandId, envelope));
            while (_events.Count > MaxLoggedEvents)
            {
                _events.RemoveAt(0);
            }

            foreach (var client in _clients.ToList())
            {
                if (!client.Enqueue(envelope))
                {
                    _clients.Remove(client);
                    client.Queue.Writer.TryComplete();
                    _log("client dropped: too slow");
                }
            }
        }
    }

    private void Publish(IpcEnvelope envelope)
    {
        lock (_gate)
        {
            foreach (var client in _clients.ToList())
            {
                if (!client.Enqueue(envelope))
                {
                    // A client that cannot keep up is dropped rather than letting memory grow without bound.
                    _clients.Remove(client);
                    client.Queue.Writer.TryComplete();
                    _log("client dropped: too slow");
                }
            }
        }
    }

    public void Dispose()
    {
        _progressTimer.Dispose();
        _parts.Authority.Raised -= OnApprovalRaised;
        _parts.Authority.Resolved -= OnApprovalResolved;
        _parts.Brain.Observer = null;
        if (_parts.Schedules is { } owned)
        {
            owned.Changed -= OnScheduleEvent;
        }

        if (_parts.Agent is { } ownedAgent)
        {
            ownedAgent.Changed -= OnAgentEvent;
        }

        if (_parts.Tasks is { } ownedTasks)
        {
            ownedTasks.Changed -= OnRunsChanged;
        }

        foreach (var source in _correlations.Values)
        {
            source.Cancel();
        }
    }

    private sealed class ServerClient(IpcChannel channel)
    {
        public int Backlog;

        public IpcChannel Channel { get; } = channel;

        public Channel<IpcEnvelope> Queue { get; } = System.Threading.Channels.Channel.CreateUnbounded<IpcEnvelope>();

        public Task Writer { get; set; } = Task.CompletedTask;

        public bool Enqueue(IpcEnvelope envelope)
        {
            if (Interlocked.Increment(ref Backlog) > MaxQueuedPerClient)
            {
                return false;
            }

            return Queue.Writer.TryWrite(envelope);
        }
    }
}
