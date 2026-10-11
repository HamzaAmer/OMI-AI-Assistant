using Jarvis.Brain;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Llm;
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
            || !LlmSettings.TryLoadSelected(getEnvironmentVariable, out var llm, out problem))
        {
            error.WriteLine(problem);
            return 1;
        }

        var runtime = createRuntime();
        var api = createApi(telegram);
        var store = new PendingApprovalStore(new SqliteDatabase(runtime.DatabasePath));
        var gate = new TelegramApprovalGate(api, store, telegram.OwnerUserId, time);
        var observed = new ObservedExecutor(runtime.Executor);
        var registry = WindowsTools.CreateRegistry(systemStatus, observed);
        var brain = new BrainService(createLlm(llm), registry, gate);
        var transport = new TelegramTransport(api, telegram.OwnerUserId, brain, gate, store, registry, time, output);
        observed.Executed += transport.OnExecutedAsync;

        output.WriteLine("JARVIS v0.1 — Telegram");
        output.WriteLine($"Model: {llm.Model}");
        output.WriteLine("Listening for the owner on Telegram. Press Ctrl+C to stop.");
        await transport.RunAsync(cancellationToken);
        output.WriteLine("Stopped.");
        return 0;
    }
}
