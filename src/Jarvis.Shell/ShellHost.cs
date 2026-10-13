using Jarvis.Brain;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Memory;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.SystemControl;
using Jarvis.Infrastructure.Telegram;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Shell;

/// <summary>Answers "can this command's result go over the chat?": a command that came from the desktop is answered on the desktop.</summary>
public sealed class OriginAwareDelivery(IOwnerDelivery inner) : IOwnerDelivery
{
    public bool CanDeliver => inner.CanDeliver && CommandOrigin.Current != CommandOrigin.Desktop;

    public long MaxFileBytes => inner.MaxFileBytes;

    public Task<bool> SendFileAsync(string path, string caption, CancellationToken cancellationToken) => inner.SendFileAsync(path, caption, cancellationToken);

    public Task<bool> SendPhotoAsync(string path, string caption, CancellationToken cancellationToken) => inner.SendPhotoAsync(path, caption, cancellationToken);
}

/// <summary>Used when no AI provider is configured: every request fails with a plain message, so the shell stays alive and honest.</summary>
public sealed class UnavailableLlm : ILlmClient
{
    public Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default) =>
        throw new LlmException("No AI provider is configured.");
}

/// <summary>
/// Composes the real runtime for the desktop shell: exactly the pieces the Telegram host uses (the Brain, the scheduler, the protected
/// execution path, Computer Control, the Telegram transport), in this one process, behind a single-instance lock. The window never
/// touches any of it directly; it talks to <see cref="Core"/>.
/// </summary>
public sealed class ShellHost : IAsyncDisposable
{
    private readonly RuntimeInstanceLock _lock;
    private readonly CancellationTokenSource _cancel = new();
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly CommandScheduler _scheduler;
    private Task? _telegramLoop;

    private ShellHost(RuntimeInstanceLock instance, ShellCore core, ComputerControl computer, string dataDirectory, CommandScheduler scheduler, ShellSettingsStore settings)
    {
        _lock = instance;
        Core = core;
        Computer = computer;
        DataDirectory = dataDirectory;
        _scheduler = scheduler;
        Settings = settings;
    }

    public ShellCore Core { get; }

    public ComputerControl Computer { get; }

    public string DataDirectory { get; }

    public ShellSettingsStore Settings { get; }

    /// <summary>Starts the runtime, or returns null with a plain reason (another JARVIS already runs for this profile).</summary>
    public static ShellHost? Create(IShellDispatcher ui, Func<string, string?> env, out string? problem)
    {
        var dataDirectory = LocalRuntime.DefaultDataDirectory(env);
        Directory.CreateDirectory(dataDirectory);
        var instance = RuntimeInstanceLock.TryAcquire(dataDirectory);
        if (instance is null)
        {
            problem = "JARVIS is already running (the desktop app or another host). Close it first.";
            return null;
        }

        _ = Task.Run(ApplicationCatalog.Default.Refresh);
        var runtime = LocalRuntime.Create(dataDirectory);
        var computer = runtime.Computer;
        var statusProvider = new WindowsSystemStatusProvider();
        var settingsStore = new ShellSettingsStore(Path.Combine(dataDirectory, "desktop-settings.json"));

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

        var observed = new ObservedExecutor(runtime.Executor);
        var registry = WindowsTools.CreateRegistry(statusProvider, observed, desktop: runtime.Desktop, computer: computer);
        var scheduler = new CommandScheduler(6);

        ShellCore? core = null;
        ILlmClient llm = new UnavailableLlm();
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        if (LlmSettings.TryLoadChain(env, out var chain, out _))
        {
            llm = new BoundedLlmClient(
                LlmClientFactory.CreateChain(chain, settings => LlmClientFactory.Create(http, settings), line => core?.NoteProviderLine(line)), 2);
        }

        var brain = new BrainService(llm, registry, new SlotReleasingApprovalGate(gate)) { LocalRouter = new LocalIntentRouter() };
        brain.Timing += timing => core?.NoteProviderLine(timing.ToLine());
        var memory = PersonalMemoryModule.Attach(registry, brain, runtime.DatabasePath);
        core = new ShellCore(
            brain,
            scheduler,
            authority,
            ui,
            new ShellCoreOptions
            {
                Progress = computer.Progress,
                Status = new WindowsStatusSource(WindowsSystemBackend.Default),
                Apps = new DesktopAppSource(runtime.Desktop),
                RunTool = (tool, json, ct) => RunLowRiskAsync(registry, tool, json, ct),
                Memory = memory,
            });

        var host = new ShellHost(instance, core, computer, dataDirectory, scheduler, settingsStore);
        if (api is not null && telegramGate is not null && store is not null)
        {
            var transport = new TelegramTransport(api, owner, brain, telegramGate, store, registry, TimeProvider.System, TextWriter.Null, scheduler, computer);
            observed.Executed += transport.OnExecutedAsync;
            core.SetTelegram(TelegramStatus.Connecting);
            transport.LinkChanged += state => core.SetTelegram(state switch
            {
                TelegramLinkState.Connected => TelegramStatus.Connected,
                TelegramLinkState.Disconnected => TelegramStatus.Disconnected,
                _ => TelegramStatus.Connecting,
            });
            host._telegramLoop = Task.Run(() => transport.RunAsync(host._cancel.Token));
        }
        else
        {
            core.SetTelegram(TelegramStatus.NotConfigured);
        }

        core.Start();

        problem = null;
        return host;
    }

    private static async Task<ToolResult> RunLowRiskAsync(ToolRegistry registry, string tool, string json, CancellationToken cancellationToken)
    {
        if (registry.Validate(new ToolCall("shell", tool, json)) is not ToolValidation.Valid valid)
        {
            return ToolResult.Error("That action is not valid.");
        }

        // The shell has no approval power: anything that is not routine is refused here and has to come through a command and its card.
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

    public async ValueTask DisposeAsync()
    {
        Core.Dispose();
        _cancel.Cancel();
        try
        {
            await _scheduler.StopAsync();
            if (_telegramLoop is not null)
            {
                await _telegramLoop.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
        {
            // Closing must never hang on a polling request.
        }

        _http.Dispose();
        _lock.Dispose();
    }
}
