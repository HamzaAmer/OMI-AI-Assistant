using Omi.Brain;
using Omi.Infrastructure.Apps;
using Omi.Infrastructure.Capabilities;
using Omi.Infrastructure.Computer;
using Omi.Infrastructure.Google;
using Omi.Infrastructure.Llm;
using Omi.Infrastructure.Memory;
using Omi.Infrastructure.Runtime;
using Omi.Infrastructure.SystemControl;
using Omi.Infrastructure.Telegram;
using Omi.Infrastructure.Windows;
using Omi.Ipc;
using Omi.Intelligence;
using Omi.Scheduling;
using Omi.Shell;

namespace Omi.Runtime;

/// <summary>A small bounded runtime log. It records lifecycle, never keys, tokens, memory text or conversation.</summary>
public sealed class RuntimeLog(string path)
{
    private const long MaxBytes = 256 * 1024;
    private readonly object _gate = new();

    public void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    File.Move(path, path + ".1", overwrite: true);
                }

                File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // Diagnostics are best effort.
            }
        }
    }
}

/// <summary>Lets code that writes diagnostics to a TextWriter (the Telegram transport) write to the runtime log instead.</summary>
internal sealed class RuntimeLogWriter(Action<string> write) : TextWriter
{
    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

    public override void Write(char value)
    {
    }

    public override void Write(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            write(value.Trim());
        }
    }

    public override void WriteLine(string? value) => Write(value);
}

/// <summary>Everything one runtime needs, assembled once. The Telegram transport is optional (not configured, or a test without one).</summary>
public sealed class RuntimeBuild : IDisposable
{
    public required RuntimeParts Parts { get; init; }

    public TelegramTransport? Telegram { get; init; }

    public IDisposable? Resources { get; init; }

    /// <summary>The voice transport (microphone, speech providers, speaker). Null when voice is switched off for this runtime.</summary>
    public VoiceRuntime? Voice { get; init; }

    public VoiceBridge? VoiceBridge { get; init; }

    /// <summary>The local reminder sink the IPC service attaches itself to.</summary>
    public RuntimeActivityChannel? DesktopReminders { get; init; }

    /// <summary>The morning brief and heads-ups (null without scheduling). It only tells the owner; it never acts.</summary>
    public ProactiveService? Proactive { get; init; }

    /// <summary>The local sink of proactive notices the IPC service attaches itself to.</summary>
    public RuntimeNoticeChannel? DesktopNotices { get; init; }

    /// <summary>Receives provider-failover diagnostic lines once the IPC service exists.</summary>
    public Action<string> ProviderSink { get; set; } = _ => { };

    public void Dispose() => Resources?.Dispose();
}

/// <summary>Builds the production runtime: the same pieces the Telegram host used, in the one authoritative process.</summary>
public static class RuntimeComposition
{
    public static RuntimeBuild Build(Func<string, string?> env, string dataDirectory, Action<string> log, bool layerVoiceEnvironment = false)
    {
        log("startup: configuration");
        ApplicationCatalog.Default.WarmUp();
        log("startup: database and memory");
        var runtime = LocalRuntime.Create(dataDirectory);
        var computer = runtime.Computer;
        var statusProvider = new WindowsSystemStatusProvider();

        TelegramApprovalGate? telegramGate = null;
        TelegramBotApi? api = null;
        PendingApprovalStore? store = null;
        long owner = 0;
        if (TelegramSettings.TryLoad(env, out var telegram, out _))
        {
            owner = telegram.OwnerUserId;
            api = new TelegramBotApi(telegram.Token);
            store = new PendingApprovalStore(new SqliteDatabase(runtime.DatabasePath));
            telegramGate = new TelegramApprovalGate(api, store, owner, TimeProvider.System);
            computer.Delivery = new OriginAwareDelivery(new TelegramOwnerDelivery(api, owner));
        }

        IApprovalAuthority authority;
        IApprovalGate gate;
        if (telegramGate is not null)
        {
            authority = new TelegramApprovalAuthority(telegramGate);
            gate = telegramGate;
        }
        else
        {
            var local = new LocalApprovalGate();
            authority = local;
            gate = local;
        }

        log("startup: policy, capability runtime and tools");
        var observed = new ObservedExecutor(runtime.Executor);
        var registry = WindowsTools.CreateRegistry(statusProvider, observed, desktop: runtime.Desktop, computer: computer, control: runtime.Control);
        var scheduler = new CommandScheduler(6);

        // The durable scheduler: schedules and occurrences live in the runtime database; the tools are reached by the local router.
        var schedules = new SchedulerService(new SqliteScheduleStore(new SqliteDatabase(runtime.DatabasePath)), TimeProvider.System, log);
        // The personal agent: structured working context (projects, goals, follow-ups, focus) in the same database. It reads schedules and
        // memory and writes only its own records; it has no way to invoke a capability.
        var agentEnvironment = new RuntimeAgentEnvironment(schedules);
        var agent = new PersonalAgent(new SqliteAgentStore(new SqliteDatabase(runtime.DatabasePath)), TimeProvider.System, agentEnvironment);
        registry.Register(ScheduleTools.CreateAll(schedules, new FocusScheduleLinker(agent)));
        registry.Register(AgentTools.CreateAll(agent));
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        // Google (Calendar and Gmail): the owner's own account, connected on the Settings page. The grant is read fresh from the encrypted
        // owner settings on every use, so connecting or disconnecting needs no restart; until then the tools say how to connect. Reading is
        // tap-free; adding an event and sending an email each wait for the owner's approval.
        var google = new GoogleApi(new GoogleAccount(() => GoogleCredentials.Load(dataDirectory, env), http), http, () => schedules.Zone);
        registry.Register(GoogleTools.CreateAll(google, () => schedules.Zone));
        var calendar = new GoogleTools.CalendarFeed(google);

        // Live information (weather, prices, news, web search): read-only, fixed allow-listed hosts only (WebFetcher), no redirects, capped
        // answers. The search key and the owner's default city are read at call time (the environment first, then the encrypted owner
        // settings), so saving them on the Settings page or by voice needs no restart.
        string? WebSetting(string name) => env(name) is { Length: > 0 } fromEnv ? fromEnv : OwnerSettings.Load(dataDirectory).GetValueOrDefault(name);
        var web = new Omi.Infrastructure.Web.WebFetcher(Omi.Infrastructure.Web.WebFetcher.CreateClient());
        var liveInfo = new Omi.Infrastructure.Web.LiveInfo(
            web,
            new Omi.Infrastructure.Web.TavilySearch(web, () => WebSetting(Omi.Infrastructure.Web.TavilySearch.KeyName)),
            () => WebSetting("OMI_DEFAULT_CITY"));
        registry.Register(Omi.Infrastructure.Web.WebTools.CreateAll(liveInfo, city =>
        {
            var saved = OwnerSettings.Load(dataDirectory).ToDictionary(p => p.Key, p => p.Value);
            saved["OMI_DEFAULT_CITY"] = city;
            OwnerSettings.Save(dataDirectory, saved);
        }));

        // Proactivity: the owner's limits for the morning brief and heads-ups, changed only by the owner's own explicit commands. The brief
        // and the heads-ups include the Google Calendar's events once it is connected.
        var proactivity = new Proactivity(schedules);
        registry.Register(ProactiveTools.CreateAll(proactivity, agent, calendar));

        // Agent tasks (multi-step work): started and steered by the deterministic router through this hidden tool. The runtime itself needs
        // the Brain, so the tool reaches it lazily.
        Omi.Agents.AgentRuntime? tasks = null;
        registry.Register(AgentTaskTools.CreateAll(() => tasks, () => agent.Focus()?.Name));

        var holder = new RuntimeBuildHolder();
        ILlmClient llm = new UnavailableLlm();
        // The real host also reads the user and machine environment of Windows, so a key set after the launcher started is still found.
        var llmEnvironment = layerVoiceEnvironment ? Omi.Infrastructure.Voice.VoiceEnvironment.Layered(env) : env;
        if (LlmSettings.TryLoadChain(llmEnvironment, out var chain, out var chainProblem))
        {
            log("startup: providers (" + string.Join(", ", chain.Select(s => s.Provider.ToString().ToLowerInvariant() + "/" + s.Model)) + "; keys present)");
            llm = new BoundedLlmClient(
                LlmClientFactory.CreateChain(chain, settings => LlmClientFactory.Create(http, settings), line => holder.Sink(line)), 2);
        }
        else
        {
            // Variable names only (never a value): why no text model is available.
            log("startup: providers not configured (" + chainProblem + ")");
        }

        var brain = new BrainService(llm, registry, new SlotReleasingApprovalGate(gate)) { LocalRouter = new LocalIntentRouter() };
        brain.Timing += timing => log(timing.ToLine());
        var memory = PersonalMemoryModule.Attach(registry, brain, runtime.DatabasePath);
        agentEnvironment.Memory = () => memory;
        log("startup: " + brain.ToolCatalog.ToLine());
        brain.AgentContext = new AgentContextAdapter(agent);

        // The agent runtime: durable runs in the same database, planned and steered through the provider chain, every action executed by
        // the Brain's own tool pipeline (registry, approval, audit, runtime). It owns no capability and no scheduler.
        var agentCatalog = new BrainAgentCatalog(registry);
        tasks = new Omi.Agents.AgentRuntime(
            new Omi.Infrastructure.Agents.SqliteAgentRunStore(new SqliteDatabase(runtime.DatabasePath)),
            new BrainAgentModel(llm),
            new BrainAgentExecutor(brain, agentCatalog),
            agentCatalog,
            new AgentFactsAdapter(new JournalExecutionFacts(runtime.Journal)));
        if (api is not null)
        {
            // A run started from Telegram (or by a schedule) tells the owner there; every client also gets it over IPC.
            tasks.Notice += notice =>
            {
                if (AgentNoticeFormat.ToTelegram(notice) is { } text)
                {
                    _ = api.SendTextAsync(owner, text, null, CancellationToken.None);
                }
            };
        }

        // A voice note sent to the Telegram bot uses the SAME speech provider configuration and the SAME lexicon as the microphone.
        TelegramVoiceNotes? voiceNotes = null;
        Omi.Voice.SpeechLexicon? lexicon = null;
        if (env("OMI_VOICE_DISABLED") != "1")
        {
            var noteEnvironment = layerVoiceEnvironment ? Omi.Infrastructure.Voice.VoiceEnvironment.Layered(env) : env;
            lexicon = new Omi.Voice.SpeechLexicon(Path.Combine(dataDirectory, "voice-lexicon.json"));
            voiceNotes = new TelegramVoiceNotes(
                new Omi.Infrastructure.Voice.ConfiguredSttProvider(() => Omi.Infrastructure.Voice.VoiceProviderSettings.Load(noteEnvironment), http),
                lexicon,
                Omi.Infrastructure.Voice.VoiceSettingsStore.Load(dataDirectory).Language);
        }

        TelegramTransport? transport = null;
        if (api is not null && telegramGate is not null && store is not null)
        {
            transport = new TelegramTransport(api, owner, brain, telegramGate, store, registry, TimeProvider.System, new RuntimeLogWriter(log), scheduler, computer, voiceNotes);
            observed.Executed += transport.OnExecutedAsync;
        }

        // A due command goes through the SAME scheduler and Brain as a typed one (origin "scheduled"); reminders go to the channels.
        var desktopReminders = new RuntimeActivityChannel();
        var channels = new List<IReminderChannel> { desktopReminders };
        if (api is not null)
        {
            channels.Add(new TelegramReminderChannel(api, owner));
        }

        schedules.Handler = new ScheduledOccurrenceHandler(
            channels, (request, trace, ct) => RunScheduledAsync(scheduler, brain, request, trace, ct), authority, log, new JournalExecutionFacts(runtime.Journal));

        // The morning brief and heads-ups reach the owner on the same channels as reminders.
        var desktopNotices = new RuntimeNoticeChannel();
        var noticeChannels = new List<INoticeChannel> { desktopNotices };
        if (api is not null)
        {
            noticeChannels.Add(new TelegramNoticeChannel(api, owner));
        }

        var proactive = new ProactiveService(proactivity, agent, noticeChannels, TimeProvider.System, log, calendar);

        var parts = new RuntimeParts
        {
            Schedules = schedules,
            Agent = agent,
            Tasks = tasks,
            Brain = brain,
            Scheduler = scheduler,
            Authority = authority,
            Memory = memory,
            Status = new WindowsStatusSource(WindowsSystemBackend.Default),
            Apps = new DesktopAppSource(runtime.Desktop),
            Progress = computer.Progress,
            RunQuickTool = (tool, json, ct) => RunLowRiskAsync(registry, tool, json, ct),
        };
        // Voice is a transport of this runtime, like Telegram. It is built idle: nothing listens until the owner turns it on, and a
        // missing speech key or microphone makes only voice unavailable.
        VoiceBridge? voiceBridge = null;
        VoiceRuntime? voice = null;
        if (env("OMI_VOICE_DISABLED") != "1")
        {
            try
            {
                voiceBridge = new VoiceBridge(authority);
                // The voice keys are also looked up in the user and machine environment of Windows, so a key set after the runtime
                // (or its launcher) started is still found. Tests pass their own environment and never reach the real one.
                var voiceEnvironment = layerVoiceEnvironment ? Omi.Infrastructure.Voice.VoiceEnvironment.Layered(env) : env;
                voice = VoiceRuntime.Create(voiceEnvironment, dataDirectory, http, voiceBridge, log);
                if (lexicon is not null)
                {
                    voiceBridge.UseLexicon(lexicon);
                }
            }
            catch (Exception failure)
            {
                log("voice: unavailable (" + failure.GetType().Name + ")");
                voice = null;
                voiceBridge = null;
            }
        }

        var result = new RuntimeBuild
        {
            Parts = parts, Telegram = transport, Resources = http, DesktopReminders = desktopReminders, Voice = voice, VoiceBridge = voiceBridge,
            Proactive = proactive, DesktopNotices = desktopNotices,
        };
        holder.Target = result;
        return result;
    }

    // The provider chain is built before the IPC service exists; its lines are routed through the build once it does.
    private sealed class RuntimeBuildHolder
    {
        public RuntimeBuild? Target { get; set; }

        public void Sink(string line) => Target?.ProviderSink(line);
    }

    // One scheduled command: the same scheduler slot, Brain, tools and approvals as any other command.
    public static Task<BrainReply> RunScheduledAsync(
        CommandScheduler scheduler, BrainService brain, string request, IExecutionTrace trace, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<BrainReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Submit(async token =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
            using var origin = CommandOrigin.Begin(CommandOrigin.Scheduled);
            using var traced = ExecutionTrace.Begin(trace);
            try
            {
                completion.TrySetResult(await brain.RespondAsync(request, linked.Token));
            }
            catch (OperationCanceledException)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception failure)
            {
                completion.TrySetResult(new BrainReply("The scheduled command could not complete (" + failure.GetType().Name + ").", false, true, null, 0) { Route = "error" });
            }
        });
        return completion.Task;
    }

    /// <summary>A client's quick action is a low-risk tool only: it has no approval power, so anything else is refused here.</summary>
    private static async Task<ToolResult> RunLowRiskAsync(ToolRegistry registry, string tool, string json, CancellationToken cancellationToken)
    {
        if (tool is not ("focus_window" or "minimize_window" or "maximize_window" or "restore_window" or "fs_open"))
        {
            return ToolResult.Error("That action is not available as a quick action.");
        }

        if (registry.Validate(new ToolCall("quick", tool, json)) is not ToolValidation.Valid valid)
        {
            return ToolResult.Error("That action is not valid.");
        }

        if (valid.Tool.SafetyOf(valid.Arguments) is not (ToolSafety.LowRiskAction or ToolSafety.ReadOnlySafe))
        {
            return ToolResult.Error("That action needs approval.");
        }

        if (valid.Tool.Precheck is not null && await valid.Tool.Precheck(valid.Arguments, cancellationToken) is { } refused)
        {
            return refused;
        }

        return await valid.Tool.Execute(valid.Arguments, cancellationToken);
    }
}

public sealed class RuntimeStartOptions
{
    public required string DataDirectory { get; init; }

    public Func<string, string?> Environment { get; init; } = System.Environment.GetEnvironmentVariable;

    /// <summary>Overrides the pipe name (tests use their own so they never touch a real runtime).</summary>
    public string? PipeName { get; init; }

    /// <summary>True for the real host: voice keys are also read from the user and machine environment of Windows.</summary>
    public bool LayerVoiceEnvironment { get; init; }

    /// <summary>A prepared runtime (tests). When null the production composition is built from the environment.</summary>
    public RuntimeBuild? Build { get; init; }
}

/// <summary>
/// The always-on OMI runtime process. It holds the single-instance lock, owns Brain, scheduler, memory, approvals, providers and
/// Telegram, and serves clients over a local pipe. It starts in a fixed order and reports Ready only after everything it was
/// asked to start is up; it stops in the reverse order without killing running work blindly.
/// </summary>
public sealed class RuntimeHostApp : IAsyncDisposable
{
    private readonly RuntimeInstanceLock _lock;
    private readonly RuntimeBuild _build;
    private readonly RuntimeIpcService _service;
    private readonly IpcServer _server;
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<string> _log;
    private Task? _telegramLoop;
    private int _stopped;

    private RuntimeHostApp(RuntimeInstanceLock instance, RuntimeBuild build, RuntimeIpcService service, IpcServer server, Action<string> log)
    {
        _lock = instance;
        _build = build;
        _service = service;
        _server = server;
        _log = log;
    }

    public RuntimeIpcService Service => _service;

    public string PipeName { get; private init; } = string.Empty;

    /// <summary>Completes when someone asked the runtime to stop (a client's request, or <see cref="RequestStop"/>).</summary>
    public Task StopRequested => _stopRequested.Task;

    public void RequestStop() => _stopRequested.TrySetResult();

    /// <summary>Starts the runtime, or returns null with a plain reason (another OMI runtime already runs for this profile).</summary>
    public static RuntimeHostApp? Start(RuntimeStartOptions options, out string? problem)
    {
        Directory.CreateDirectory(options.DataDirectory);
        var instance = RuntimeInstanceLock.TryAcquire(options.DataDirectory);
        if (instance is null)
        {
            problem = "OMI is already running for this profile.";
            return null;
        }

        var logFile = new RuntimeLog(Path.Combine(options.DataDirectory, "runtime.log"));
        void log(string line) => logFile.Write(line);
        log("startup: begin (protocol " + IpcProtocol.Version + ")");
        try
        {
            var build = options.Build ?? RuntimeComposition.Build(options.Environment, options.DataDirectory, log, options.LayerVoiceEnvironment);
            var service = new RuntimeIpcService(build.Parts, log);
            build.ProviderSink = service.NoteProviderLine;
            if (build.DesktopReminders is { } reminders)
            {
                reminders.Sink = service.RecordReminder;
            }

            if (build.DesktopNotices is { } notices)
            {
                notices.Sink = service.RecordNotice;
            }

            var pipeName = options.PipeName ?? IpcProtocol.PipeName(options.DataDirectory);
            var server = new IpcServer(pipeName, service.HandleConnectionAsync);
            var app = new RuntimeHostApp(instance, build, service, server, log) { PipeName = pipeName };
            service.ShutdownRequested += app.RequestStop;

            if (build.Telegram is { } transport)
            {
                log("startup: telegram");
                service.SetTelegram(TelegramStatus.Connecting);
                transport.LinkChanged += state => service.SetTelegram(state switch
                {
                    TelegramLinkState.Connected => TelegramStatus.Connected,
                    TelegramLinkState.Disconnected => TelegramStatus.Disconnected,
                    _ => TelegramStatus.Connecting,
                });
                app._telegramLoop = Task.Run(() => app.SuperviseTelegramAsync(transport, service));
            }
            else
            {
                service.SetTelegram(TelegramStatus.NotConfigured);
            }

            server.Start();
            build.Voice?.Attach(service, build.VoiceBridge);
            build.Parts.Schedules?.Start();

            // Agent tasks pick up where a restart left them: waiting stays waiting, paused stays paused, interrupted work is made safe first.
            build.Parts.Tasks?.Recover();
            service.RaiseAgentNotices();
            build.Proactive?.Start();
            log("startup: ready");
            problem = null;
            return app;
        }
        catch (Exception failure)
        {
            log("startup failed: " + failure.GetType().Name);
            instance.Dispose();
            problem = "OMI could not start (" + failure.GetType().Name + ").";
            return null;
        }
    }

    // The poll loop belongs to the runtime, not to any client. It already retries network errors itself; this only guards against the
    // loop faulting outright: it is logged, shown as disconnected, and restarted a bounded number of times.
    private async Task SuperviseTelegramAsync(Omi.Infrastructure.Telegram.TelegramTransport transport, RuntimeIpcService service)
    {
        const int maxRestarts = 5;
        var restarts = new Queue<DateTimeOffset>();
        while (!_cancel.IsCancellationRequested)
        {
            try
            {
                _log("telegram: polling loop starting");
                await transport.RunAsync(_cancel.Token);
                _log("telegram: polling loop ended" + (_cancel.IsCancellationRequested ? " (runtime stopping)" : " unexpectedly"));
                return;
            }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
            {
                return;
            }
            catch (Exception failure)
            {
                _log("telegram: polling loop failed (" + failure.GetType().Name + ")");
            }

            service.SetTelegram(TelegramStatus.Disconnected);
            var now = DateTimeOffset.UtcNow;
            while (restarts.Count > 0 && now - restarts.Peek() > TimeSpan.FromMinutes(10))
            {
                restarts.Dequeue();
            }

            if (restarts.Count >= maxRestarts)
            {
                _log("telegram: restart limit reached; staying disconnected until the runtime restarts");
                return;
            }

            restarts.Enqueue(now);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * restarts.Count)), _cancel.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Graceful stop: tell clients, stop accepting, stop Telegram, let running work be cancelled by the scheduler, release the lock.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        _log("shutdown: begin");
        _stopRequested.TrySetResult();
        _service.AnnounceShutdown();
        await _server.DisposeAsync();
        await _cancel.CancelAsync();
        if (_build.Voice is { } voice)
        {
            // The microphone is released first; a voice turn that is still running is simply abandoned with the scheduler.
            await voice.StopAsync();
        }

        try
        {
            if (_build.Proactive is { } proactive)
            {
                await proactive.StopAsync();
            }

            if (_build.Parts.Schedules is { } schedules)
            {
                await schedules.StopAsync();
            }

            // Agent runs are left exactly as they are (running, waiting, paused): the next start recovers them.
            if (_build.Parts.Tasks is { } tasks)
            {
                await tasks.StopAsync();
            }

            await _build.Parts.Scheduler.StopAsync();
            if (_telegramLoop is not null)
            {
                await _telegramLoop.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
        {
            // Closing never hangs on a polling request.
        }

        _service.Dispose();
        _build.Proactive?.Dispose();
        _build.Voice?.Dispose();
        _build.Dispose();
        _cancel.Dispose();
        _lock.Dispose();
        _log("shutdown: done");
    }
}
