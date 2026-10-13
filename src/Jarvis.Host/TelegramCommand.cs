using Jarvis.Brain;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Memory;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.Telegram;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Host;

/// <summary>
/// The Telegram transport for the same Brain, registry and protected execution path as the local chat. It only validates the
/// configuration and composes: the Brain gets the Telegram approval gate instead of the console one.
/// </summary>
public static class TelegramCommand
{
    internal static int IntSetting(Func<string, string?> get, string name, int fallback, int min, int max) =>
        int.TryParse(get(name), out var value) && value >= min && value <= max ? value : fallback;

    public static async Task<int> RunAsync(
        Func<string, string?> getEnvironmentVariable,
        Func<LlmSettings, ILlmClient> createLlm,
        Func<TelegramSettings, ITelegramApi> createApi,
        ISystemStatusProvider systemStatus,
        Func<LocalRuntime> createRuntime,
        TimeProvider time,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (!TelegramSettings.TryLoad(getEnvironmentVariable, out var telegram, out var problem)
            || !LlmSettings.TryLoadChain(getEnvironmentVariable, out var chain, out problem))
        {
            error.WriteLine(problem);
            return 1;
        }

        var runtime = createRuntime();
        var api = createApi(telegram);
        var store = new PendingApprovalStore(new SqliteDatabase(runtime.DatabasePath));
        var gate = new TelegramApprovalGate(api, store, telegram.OwnerUserId, time);
        var observed = new ObservedExecutor(runtime.Executor);

        // Files and screenshots the owner asks for go back to them in this chat; files they send land in the controlled inbox.
        var computer = runtime.Computer;
        computer.Delivery = new TelegramOwnerDelivery(api, telegram.OwnerUserId);
        var registry = WindowsTools.CreateRegistry(systemStatus, observed, computer: computer);

        // Commands run concurrently on a bounded scheduler. Provider calls have their own, smaller bound so a burst of messages cannot
        // exceed the provider's quota. A command waiting for an approval does not hold a slot.
        var scheduler = new CommandScheduler(IntSetting(getEnvironmentVariable, "JARVIS_MAX_CONCURRENT_COMMANDS", 6, 1, 32));
        var llm = chain[0];
        var llmClient = new BoundedLlmClient(LlmClientFactory.CreateChain(chain, createLlm, line => output.WriteLine(line)), IntSetting(getEnvironmentVariable, "JARVIS_MAX_CONCURRENT_LLM_CALLS", 2, 1, 8));
        var brain = new BrainService(llmClient, registry, new SlotReleasingApprovalGate(gate)) { LocalRouter = new LocalIntentRouter() };
        brain.Timing += timing => output.WriteLine(timing.ToLine());
        PersonalMemoryModule.Attach(registry, brain, runtime.DatabasePath);
        var transport = new TelegramTransport(api, telegram.OwnerUserId, brain, gate, store, registry, time, output, scheduler, computer);
        observed.Executed += transport.OnExecutedAsync;

        output.WriteLine("JARVIS v0.1 — Telegram");
        output.WriteLine($"Model: {llm.Model}");
        output.WriteLine("Listening for the owner on Telegram. Press Ctrl+C to stop.");
        await transport.RunAsync(cancellationToken);
        output.WriteLine("Stopped.");
        return 0;
    }
}
