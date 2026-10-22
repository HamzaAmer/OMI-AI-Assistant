using System.Collections.Concurrent;
using System.Diagnostics;
using Omi.Brain;
using Omi.Ipc;
using Omi.Memory;

namespace Omi.Shell;

public enum RuntimeLink
{
    Connecting,
    Connected,
    Offline,
    VersionMismatch,
}

/// <summary>Starts the runtime process when none is reachable. Bounded by the caller; it never loops.</summary>
public interface IRuntimeLauncher
{
    bool TryLaunch();
}

/// <summary>Launches the hidden RuntimeHost executable in this user's session.</summary>
public sealed class ProcessRuntimeLauncher(string executablePath) : IRuntimeLauncher
{
    private const uint DetachedProcess = 0x00000008;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateBreakawayFromJob = 0x01000000;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public IntPtr Reserved2Pointer;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? application, System.Text.StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
        uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation information);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Starts the runtime detached from this process: its own process group and, when the caller sits in a job object (a terminal, an
    /// IDE, a launcher), outside it, so closing the Desktop (or its parent) can never take the runtime down with it. If breakaway is
    /// not permitted it falls back to an ordinary start.
    /// </summary>
    private bool TryLaunchDetached()
    {
        var startup = new StartupInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<StartupInfo>() };
        var command = new System.Text.StringBuilder("\"" + executablePath + "\"");
        if (!CreateProcessW(
                executablePath, command, IntPtr.Zero, IntPtr.Zero, false, DetachedProcess | CreateNewProcessGroup | CreateBreakawayFromJob,
                IntPtr.Zero, Path.GetDirectoryName(executablePath), ref startup, out var information))
        {
            return false;
        }

        CloseHandle(information.Thread);
        CloseHandle(information.Process);
        return true;
    }

    public bool TryLaunch()
    {
        try
        {
            if (!File.Exists(executablePath))
            {
                return false;
            }

            if (TryLaunchDetached())
            {
                return true;
            }

            using var process = Process.Start(new ProcessStartInfo(executablePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty,
            });
            return process is not null;
        }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>The RuntimeHost executable next to the running program (the normal layout), or null.</summary>
    public static string? Locate()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Omi.RuntimeHost.exe"),
            Path.Combine(AppContext.BaseDirectory, "..", "Omi.RuntimeHost", "Omi.RuntimeHost.exe"),
        };
        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
    }
}

/// <summary>Owner-controlled Windows startup entries (current user only). The runtime and the Desktop are separate choices.</summary>
public sealed class StartupRegistration(string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run")
{
    public const string RuntimeName = "OMI Runtime";
    public const string DesktopName = "OMI Desktop";

    // The names the same entries had before the product was renamed. Only MigrateLegacy reads them.
    public const string LegacyRuntimeName = "JARVIS Runtime";
    public const string LegacyDesktopName = "JARVIS Desktop";

    /// <summary>
    /// Moves a start-at-login entry registered under the old product name to the new name, pointing it at the current program (the old
    /// entry names an executable that no longer exists). Does nothing when there is no old entry.
    /// </summary>
    public void MigrateLegacy(string legacyName, string name, string? commandLine)
    {
        if (commandLine is not null && IsEnabled(legacyName))
        {
            Set(name, commandLine);
            Set(legacyName, null);
        }
    }

    public bool IsEnabled(string name)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runKeyPath);
        return key?.GetValue(name) is string;
    }

    /// <summary>Registers <paramref name="commandLine"/> to start at login, or removes the entry when null.</summary>
    public bool Set(string name, string? commandLine)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true);
            if (commandLine is null)
            {
                key.DeleteValue(name, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(name, commandLine);
            }

            return true;
        }
        catch (Exception failure) when (failure is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}

/// <summary>
/// The shell's connection to the always-on runtime. It presents the runtime to the unchanged <see cref="ShellCore"/> as a brain, an
/// approval authority, a status source, a memory panel and a progress source; every piece of state it shows lives in the runtime.
/// It reconnects with bounded backoff, replays what a late connection missed, and never starts the runtime in a loop.
/// </summary>
public sealed class RemoteRuntime : IRuntimeBrain, IApprovalAuthority, IStatusSource, IAppSource, IMemoryPanel, IProgressSource, IScheduleSource, IRunSource, IAgentSource, IVoiceControl, IAsyncDisposable
{
    public const string OfflineMessage = "OMI runtime is offline. Reconnecting… · الـ Runtime غير متصل، جارٍ إعادة الاتصال.";

    private static readonly int[] BackoffMilliseconds = [300, 600, 1000, 2000, 4000, 8000, 15000];
    private const int MaxAutoStartsPerWindow = 3;
    private static readonly TimeSpan AutoStartWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LaunchGrace = TimeSpan.FromSeconds(10);

    private readonly string _pipeName;
    private readonly IRuntimeLauncher? _launcher;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, ExecutionContext?> _contexts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenCommands = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenApprovals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownBeforeReplay = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _launches = new();
    private DateTimeOffset? _lastLaunch;
    private readonly object _gate = new();
    private volatile IpcClient? _client;
    private IReadOnlyList<MemoryRow> _memoryRows = [];
    private IReadOnlyList<ProgressInfo> _progress = [];
    private volatile bool _replaying;
    private Task? _loop;

    public RemoteRuntime(string pipeName, IRuntimeLauncher? launcher = null, Action<string>? log = null, TimeProvider? time = null)
    {
        _pipeName = pipeName;
        _launcher = launcher;
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
    }

    public IBrainObserver? Observer { get; set; }

    public RuntimeLink Link { get; private set; } = RuntimeLink.Connecting;

    public string? LinkMessage { get; private set; }

    public HealthDto? Health { get; private set; }

    public event Action<RuntimeLink>? LinkChanged;

    public event Action<HealthDto>? HealthChanged;

    public event Action<string>? TelegramChanged;

    public event Action<string>? ProviderLine;

    public event Action? ShutdownAnnounced;

    public event Action<ApprovalRaised>? Raised;

    public event Action<string, ApprovalCardState>? Resolved;

    public event Action? Changed;

    // ------------------------------------------------------------------ connection

    public void Start() => _loop ??= Task.Run(RunLoopAsync);

    private void SetLink(RuntimeLink link, string? message = null)
    {
        if (Link == link && LinkMessage == message)
        {
            return;
        }

        Link = link;
        LinkMessage = message;
        _log("link: " + link);
        try
        {
            LinkChanged?.Invoke(link);
        }
        catch (Exception)
        {
            // A listener never breaks the connection loop.
        }
    }

    private bool MayAutoStart()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            while (_launches.Count > 0 && now - _launches.Peek() > AutoStartWindow)
            {
                _launches.Dequeue();
            }

            // A runtime that was just launched needs a moment to open its pipe: do not launch another one on top of it.
            if (_lastLaunch is { } last && now - last < LaunchGrace)
            {
                return false;
            }

            return _launches.Count < MaxAutoStartsPerWindow;
        }
    }

    private void NoteLaunch()
    {
        lock (_gate)
        {
            _lastLaunch = _time.GetUtcNow();
            _launches.Enqueue(_lastLaunch.Value);
        }
    }

    private async Task RunLoopAsync()
    {
        var attempt = 0;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                SetLink(attempt == 0 ? RuntimeLink.Connecting : RuntimeLink.Offline);
                var client = await IpcClient.ConnectAsync(_pipeName, TimeSpan.FromMilliseconds(800), _stop.Token);
                if (client is null)
                {
                    if (_launcher is not null && MayAutoStart())
                    {
                        NoteLaunch();
                        _log("runtime not reachable: starting it");
                        _launcher.TryLaunch();
                    }

                    await Task.Delay(BackoffMilliseconds[Math.Min(attempt++, BackoffMilliseconds.Length - 1)], _stop.Token);
                    continue;
                }

                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                client.EventReceived += OnEvent;
                client.Disconnected += () => closed.TrySetResult();
                var hello = await client.RequestAsync(Msg.Hello, new HelloBody(IpcProtocol.Version, "desktop"), TimeSpan.FromSeconds(5), _stop.Token);
                var reply = hello.Read<HelloReply>();
                if (reply is not { Ok: true })
                {
                    SetLink(RuntimeLink.VersionMismatch, reply?.Message ?? IpcProtocol.VersionMismatchMessage);
                    await client.DisposeAsync();
                    await Task.Delay(10_000, _stop.Token);
                    continue;
                }

                _client = client;
                attempt = 0;
                if (reply.Health is { } health)
                {
                    Health = health;
                    HealthChanged?.Invoke(health);
                }

                SetLink(RuntimeLink.Connected);
                _ = Task.Run(() => HeartbeatAsync(client));
                using (_stop.Token.Register(() => closed.TrySetResult()))
                {
                    await closed.Task;
                }

                _client = null;
                await client.DisposeAsync();
                if (!_stop.IsCancellationRequested)
                {
                    _log("runtime connection lost");
                    SetLink(RuntimeLink.Offline);
                    await Task.Delay(500, _stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception failure) when (failure is IOException or TimeoutException or IpcProtocolException)
            {
                _client = null;
                try
                {
                    await Task.Delay(BackoffMilliseconds[Math.Min(attempt++, BackoffMilliseconds.Length - 1)], _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    // A light liveness check; real changes arrive as events.
    private async Task HeartbeatAsync(IpcClient client)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (client.IsConnected && await timer.WaitForNextTickAsync(_stop.Token))
            {
                var reply = await client.RequestAsync(Msg.Ping, null, TimeSpan.FromSeconds(4), _stop.Token);
                if (reply.Read<HealthDto>() is { } health)
                {
                    Health = health;
                    HealthChanged?.Invoke(health);
                }
            }
        }
        catch (Exception failure) when (failure is IOException or TimeoutException or OperationCanceledException)
        {
            // A missed beat means the link is gone; the read loop reports it.
        }
    }

    // ------------------------------------------------------------------ events from the runtime

    private void OnEvent(IpcEnvelope message)
    {
        try
        {
            Dispatch(message);
        }
        catch (Exception)
        {
            // One malformed event never stops the stream.
        }
    }

    private void Dispatch(IpcEnvelope message)
    {
        var observer = Observer;
        switch (message.Type)
        {
            case Msg.EvReplayBegin:
                lock (_gate)
                {
                    _knownBeforeReplay.Clear();
                    _knownBeforeReplay.UnionWith(_seenCommands);
                }

                _replaying = true;
                break;
            case Msg.EvReplayEnd:
                _replaying = false;
                break;
            case Msg.EvCommandStarted when message.Read<CommandStartedEvent>() is { } started:
                lock (_gate)
                {
                    if (!_seenCommands.Add(started.CommandId))
                    {
                        break;
                    }
                }

                if (started.Correlation is { } corr && _contexts.TryRemove(corr, out var context) && context is not null)
                {
                    // The command this window sent: its first event runs in the context it was sent from, so the shell links them.
                    ExecutionContext.Run(context, _ => observer?.CommandStarted(started.CommandId, started.Text, started.Origin), null);
                }
                else
                {
                    observer?.CommandStarted(started.CommandId, started.Text, started.Origin);
                }

                break;
            case Msg.EvThinking when message.Read<CommandIdEvent>() is { } thinking && !SkipReplayed(thinking.CommandId):
                observer?.Thinking(thinking.CommandId);
                break;
            case Msg.EvToolStarted when message.Read<ToolStartedEvent>() is { } tool && !SkipReplayed(tool.CommandId):
                observer?.ToolStarted(tool.CommandId, tool.Tool, tool.Description, Enum.TryParse<ToolSafety>(tool.Safety, out var safety) ? safety : ToolSafety.ReadOnlySafe);
                break;
            case Msg.EvToolFinished when message.Read<ToolFinishedEvent>() is { } done && !SkipReplayed(done.CommandId):
                observer?.ToolFinished(done.CommandId, done.Tool, done.Description, done.Success, done.Content);
                break;
            case Msg.EvCommandFinished when message.Read<CommandFinishedEvent>() is { } finished:
                observer?.CommandFinished(finished.CommandId, ToReply(finished.Reply));
                break;
            case Msg.EvApprovalRaised when message.Read<ApprovalRaisedEvent>() is { } raised:
                lock (_gate)
                {
                    if (!_seenApprovals.Add(raised.Id))
                    {
                        break;
                    }
                }

                Raised?.Invoke(new ApprovalRaised(raised.Id, raised.Summary, raised.CommandId, raised.ExpiresAt));
                break;
            case Msg.EvApprovalResolved when message.Read<ApprovalResolvedEvent>() is { } resolved:
                Resolved?.Invoke(resolved.Id, Enum.TryParse<ApprovalCardState>(resolved.State, out var state) ? state : ApprovalCardState.Expired);
                break;
            case Msg.EvMemoryChanged when message.Read<MemoryChangedEvent>() is { } memory:
                _memoryRows = [.. memory.Items.Select(i => new MemoryRow(Enum.TryParse<MemoryCategory>(i.Category, out var c) ? c : MemoryCategory.Other, i.Key, i.Value))];
                Changed?.Invoke();
                break;
            case Msg.EvSchedules when message.Read<ScheduleListDto>() is { } schedules:
                _scheduleRows = [.. schedules.Items.Select(i => new ScheduleRow(
                    i.Ref, i.Title, i.Action, i.Kind, i.Status, i.WhenText,
                    DateTimeOffset.TryParse(i.NextUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var next) ? next : null, i.LastStatus))];
                SchedulesChanged?.Invoke();
                break;
            case Msg.EvRuns when message.Read<RunListDto>() is { } runs:
                _runRows = [.. runs.Items.Select(i => new RunRow(i.Ref, i.Goal, i.Status, i.Origin, i.StepsDone, i.StepsTotal, i.CurrentStep, i.Question, i.LastEvent, i.Result))];
                RunsChanged?.Invoke();
                break;
            case Msg.EvReminder when message.Read<ReminderEvent>() is { } reminder:
                bool fresh;
                lock (_gate)
                {
                    fresh = _seenReminders.Add(reminder.OccurrenceId);
                }

                // A reminder is shown once per window, even though a reconnect replays the recent ones.
                if (fresh)
                {
                    ReminderDue?.Invoke(new ReminderNote(
                        reminder.OccurrenceId, reminder.Ref, reminder.Title, reminder.Late,
                        DateTimeOffset.TryParse(reminder.ScheduledUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : DateTimeOffset.UtcNow));
                }

                break;
            case Msg.EvVoice when message.Read<VoiceDto>() is { } voice:
                VoiceChanged?.Invoke(voice);
                break;
            case Msg.EvAgent when message.Read<AgentSnapshotDto>() is { } agent:
                _agent = agent;
                AgentChanged?.Invoke();
                break;
            case Msg.EvAgentNotice when message.Read<AgentNoticeEvent>() is { } notice:
                bool freshNotice;
                lock (_gate)
                {
                    freshNotice = _seenNotices.Add(notice.Text);
                }

                if (freshNotice)
                {
                    NoticeRaised?.Invoke(notice.Text);
                }

                break;
            case Msg.EvTelegram when message.Read<TelegramEvent>() is { } telegram:
                TelegramChanged?.Invoke(telegram.Status);
                break;
            case Msg.EvProvider when message.Read<ProviderEvent>() is { } provider:
                ProviderLine?.Invoke(provider.Line);
                break;
            case Msg.EvProgress when message.Read<ProgressEvent>() is { } progress:
                _progress = [.. progress.Items.Select(i => new ProgressInfo(i.Id, i.Verb, i.CommandId, i.Percent, i.Text))];
                break;
            case Msg.EvHealth when message.Read<HealthDto>() is { } health:
                Health = health;
                HealthChanged?.Invoke(health);
                break;
            case Msg.EvShutdown:
                ShutdownAnnounced?.Invoke();
                break;
        }
    }

    // On a reconnect the runtime replays recent activity: what this window already showed is not shown twice.
    private bool SkipReplayed(string commandId)
    {
        if (!_replaying)
        {
            return false;
        }

        lock (_gate)
        {
            return _knownBeforeReplay.Contains(commandId);
        }
    }

    private static BrainReply ToReply(ReplyDto dto) =>
        new(dto.Text, dto.Halted, dto.Failed, dto.Model, dto.Handled) { Route = dto.Route, LocalToolSucceeded = dto.LocalToolSucceeded };

    // ------------------------------------------------------------------ IRuntimeBrain

    public Task<BrainReply> RespondAsync(string text, CancellationToken cancellationToken) =>
        RunCommandAsync(Msg.Chat, corr => new ChatBody(text, corr), cancellationToken);

    public Task<BrainReply> InvokeToolAsync(string label, string tool, string argumentsJson, CancellationToken cancellationToken) =>
        RunCommandAsync(Msg.Invoke, corr => new InvokeBody(label, tool, argumentsJson, corr), cancellationToken);

    private async Task<BrainReply> RunCommandAsync(string type, Func<string, object> body, CancellationToken cancellationToken)
    {
        var client = _client ?? throw new RuntimeUnavailableException(OfflineMessage);
        var correlation = Guid.NewGuid().ToString("N");
        _contexts[correlation] = ExecutionContext.Capture();
        using var registration = cancellationToken.Register(() =>
        {
            _ = client.RequestAsync(Msg.Cancel, new CancelBody(correlation), TimeSpan.FromSeconds(3)).ContinueWith(_ => { });
        });
        try
        {
            var reply = await client.RequestAsync(type, body(correlation), Timeout.InfiniteTimeSpan);
            var dto = reply.Read<ReplyDto>() ?? throw new RuntimeUnavailableException(OfflineMessage);
            if (dto.Route == "cancelled")
            {
                throw new OperationCanceledException();
            }

            return ToReply(dto);
        }
        catch (IOException)
        {
            throw new RuntimeUnavailableException(OfflineMessage);
        }
        finally
        {
            _contexts.TryRemove(correlation, out _);
        }
    }

    // ------------------------------------------------------------------ IApprovalAuthority

    /// <summary>Decides through the runtime's own approval state: the same single decision Telegram's buttons make.</summary>
    public bool Decide(string id, bool approve)
    {
        if (_client is not { } client)
        {
            return false;
        }

        try
        {
            var reply = Task.Run(() => client.RequestAsync(Msg.Approve, new ApproveBody(id, approve), TimeSpan.FromSeconds(3))).GetAwaiter().GetResult();
            return reply.Read<AckReply>() is { Ok: true };
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ status, apps, progress

    public async Task<StatusSnapshot> ReadAsync(bool full, CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StatusSnapshot();
        }

        try
        {
            var reply = await client.RequestAsync(Msg.Status, new StatusBody(full), TimeSpan.FromSeconds(3), cancellationToken);
            return reply.Read<StatusSnapshot>() ?? new StatusSnapshot();
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            return new StatusSnapshot();
        }
    }

    IReadOnlyList<AppItem> IAppSource.Read()
    {
        if (_client is not { } client)
        {
            return [];
        }

        try
        {
            return Task.Run(() => client.RequestAsync(Msg.Apps, null, TimeSpan.FromSeconds(2))).GetAwaiter().GetResult().Read<List<AppItem>>() ?? [];
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            return [];
        }
    }

    IReadOnlyList<ProgressInfo> IProgressSource.Active() => _progress;

    /// <summary>A shell quick action (focus, minimize, maximize, open a folder), executed by the runtime.</summary>
    public async Task<ToolResult> RunQuickAsync(string tool, string argumentsJson, CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return ToolResult.Error(OfflineMessage);
        }

        try
        {
            var reply = await client.RequestAsync(Msg.Quick, new QuickBody(tool, argumentsJson), TimeSpan.FromSeconds(10), cancellationToken);
            return reply.Read<AckReply>() is { Ok: true } ? ToolResult.Ok(new { status = "success" }) : ToolResult.Error("The action did not complete.");
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            return ToolResult.Error(OfflineMessage);
        }
    }

    // ------------------------------------------------------------------ voice controls

    /// <summary>The runtime's voice state changed (or was replayed to this window on connect).</summary>
    public event Action<VoiceDto>? VoiceChanged;

    /// <summary>Sends a voice control without waiting: pressing push-to-talk must never block the window.</summary>
    public void Send(string action, string? value = null)
    {
        if (_client is not { } client)
        {
            return;
        }

        _ = client.RequestAsync(Msg.VoiceCommand, new VoiceCommandBody(action, value), TimeSpan.FromSeconds(5)).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------ IAgentSource

    private AgentSnapshotDto? _agent;
    private readonly HashSet<string> _seenNotices = new(StringComparer.Ordinal);

    private event Action? AgentChanged;

    event Action? IAgentSource.Changed
    {
        add => AgentChanged += value;
        remove => AgentChanged -= value;
    }

    public event Action<string>? NoticeRaised;

    AgentSnapshotDto? IAgentSource.Current() => _agent;

    public async Task<bool> SetFocusAsync(string name, CancellationToken cancellationToken = default)
    {
        if (_client is not { } client)
        {
            return false;
        }

        try
        {
            var reply = await client.RequestAsync(Msg.AgentFocus, new AgentNameBody(name), TimeSpan.FromSeconds(5), cancellationToken);
            return reply.Read<AgentReplyDto>() is { Ok: true };
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            return false;
        }
    }

    public async Task<bool> ResolveLoopAsync(int reference, CancellationToken cancellationToken = default)
    {
        if (_client is not { } client)
        {
            return false;
        }

        try
        {
            var reply = await client.RequestAsync(Msg.AgentLoopResolve, new AgentRefBody(reference), TimeSpan.FromSeconds(5), cancellationToken);
            return reply.Read<AgentReplyDto>() is { Ok: true };
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ IRunSource

    private IReadOnlyList<RunRow> _runRows = [];

    private event Action? RunsChanged;

    event Action? IRunSource.Changed
    {
        add => RunsChanged += value;
        remove => RunsChanged -= value;
    }

    IReadOnlyList<RunRow> IRunSource.Items() => _runRows;

    async Task<bool> IRunSource.ActAsync(int reference, string action, string? text, CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return false;
        }

        try
        {
            var reply = await client.RequestAsync(Msg.RunAct, new RunActionBody(reference, action, text), TimeSpan.FromSeconds(5), cancellationToken);
            return reply.Read<AckReply>() is { Ok: true };
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ IScheduleSource

    private IReadOnlyList<ScheduleRow> _scheduleRows = [];
    private readonly HashSet<string> _seenReminders = new(StringComparer.Ordinal);

    private event Action? SchedulesChanged;

    event Action? IScheduleSource.Changed
    {
        add => SchedulesChanged += value;
        remove => SchedulesChanged -= value;
    }

    public event Action<ReminderNote>? ReminderDue;

    IReadOnlyList<ScheduleRow> IScheduleSource.Items() => _scheduleRows;

    public async Task<bool> ActAsync(int reference, string action, CancellationToken cancellationToken = default)
    {
        if (_client is not { } client)
        {
            return false;
        }

        try
        {
            var reply = await client.RequestAsync(Msg.ScheduleAct, new ScheduleActionBody(reference, action), TimeSpan.FromSeconds(5), cancellationToken);
            return reply.Read<AckReply>() is { Ok: true };
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ IMemoryPanel

    public IReadOnlyList<MemoryRow> Items() => _memoryRows;

    public MemoryImportPreview Prepare(string fileName, string json)
    {
        if (_client is not { } client)
        {
            throw new RuntimeUnavailableException(OfflineMessage);
        }

        try
        {
            var reply = Task.Run(() => client.RequestAsync(Msg.MemoryPrepare, new MemoryPrepareBody(fileName, json), TimeSpan.FromSeconds(15))).GetAwaiter().GetResult();
            return reply.Read<MemoryImportPreview>() ?? MemoryImportPreview.Failed(fileName, "The runtime could not read the file.");
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            throw new RuntimeUnavailableException(OfflineMessage);
        }
    }

    public void Discard(string token) => Fire(Msg.MemoryDiscard, new TokenBody(token));

    public void Forget(MemoryCategory category, string key) => Fire(Msg.MemoryForget, new ForgetBody(category.ToString(), key));

    private void Fire(string type, object body)
    {
        if (_client is not { } client)
        {
            return;
        }

        try
        {
            Task.Run(() => client.RequestAsync(type, body, TimeSpan.FromSeconds(5))).GetAwaiter().GetResult();
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            // The runtime is away; the owner sees it offline.
        }
    }

    // ------------------------------------------------------------------ lifecycle commands

    /// <summary>Asks the runtime to stop completely (Telegram included). The owner chose this explicitly.</summary>
    public async Task<bool> StopRuntimeAsync()
    {
        if (_client is not { } client)
        {
            return false;
        }

        try
        {
            var reply = await client.RequestAsync(Msg.Shutdown, null, TimeSpan.FromSeconds(5));
            return reply.Read<AckReply>() is { Ok: true };
        }
        catch (Exception failure) when (failure is IOException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Stops the running runtime (if any) and starts a fresh one. An explicit owner action, so it is not rate limited.</summary>
    public async Task<bool> RestartRuntimeAsync()
    {
        await StopRuntimeAsync();
        var deadline = _time.GetUtcNow() + TimeSpan.FromSeconds(10);
        while (_client is not null && _time.GetUtcNow() < deadline)
        {
            await Task.Delay(100);
        }

        return _launcher?.TryLaunch() ?? false;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        var client = _client;
        _client = null;
        if (client is not null)
        {
            await client.DisposeAsync();
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
            {
                // Closing never hangs.
            }
        }

        _stop.Dispose();
    }
}
