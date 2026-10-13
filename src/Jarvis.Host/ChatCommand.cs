using Jarvis.Brain;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Host;

/// <summary>
/// The interactive local chat: the same Brain, tools, command scheduler, model bound and approval isolation as Telegram. Each line you
/// type becomes its own command and is accepted at once; results are printed as each command finishes.
/// </summary>
public static class ChatCommand
{
    public static async Task<int> RunAsync(
        Func<string, string?> getEnvironmentVariable,
        Func<LlmSettings, ILlmClient> createLlm,
        ISystemStatusProvider systemStatus,
        Func<IReversibleActionExecutor> createReversibleActions,
        TextReader input,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (!LlmSettings.TryLoadChain(getEnvironmentVariable, out var chain, out var problem))
        {
            error.WriteLine(problem);
            return 1;
        }

        var settings = chain[0];
        var outputLock = new object();
        var approvals = new ConsoleApprovalGate(output, outputLock);
        var scheduler = new CommandScheduler(TelegramCommand.IntSetting(getEnvironmentVariable, "JARVIS_MAX_CONCURRENT_COMMANDS", 6, 1, 32));
        var llm = new BoundedLlmClient(LlmClientFactory.CreateChain(chain, createLlm, line => { lock (outputLock) { error.WriteLine(line); } }), TelegramCommand.IntSetting(getEnvironmentVariable, "JARVIS_MAX_CONCURRENT_LLM_CALLS", 2, 1, 8));
        var brain = new BrainService(llm, WindowsTools.CreateRegistry(systemStatus, createReversibleActions()), new SlotReleasingApprovalGate(approvals));
        await ChatLoop.RunAsync(brain, settings.Model, input, output, cancellationToken, scheduler, approvals, outputLock);
        return 0;
    }
}

public static class ChatLoop
{
    /// <summary>How long an orderly exit waits for running commands before cancelling them.</summary>
    public static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(20);

    public static async Task RunAsync(
        BrainService brain, string configuredModel, TextReader input, TextWriter output, CancellationToken cancellationToken = default,
        CommandScheduler? scheduler = null, ConsoleApprovalGate? approvals = null, object? outputLock = null)
    {
        scheduler ??= new CommandScheduler();
        outputLock ??= new object();
        void Write(Action<TextWriter> write)
        {
            lock (outputLock)
            {
                write(output);
            }
        }

        Write(o =>
        {
            o.WriteLine("JARVIS v0.1 — Interactive");
            o.WriteLine($"Model: {configuredModel}");
            o.WriteLine("Type 'exit' to quit.");
        });

        while (!cancellationToken.IsCancellationRequested)
        {
            Write(o =>
            {
                o.WriteLine();
                o.Write("User: ");
            });

            string? line;
            try
            {
                line = await input.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null || string.Equals(line.Trim(), "exit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            // A line typed while a prompt is on screen answers that prompt (only "y"/"yes" approves). Otherwise it is a new command.
            if (approvals is not null && approvals.TryAnswer(line))
            {
                continue;
            }

            var request = line;
            scheduler.Submit(async token =>
            {
                BrainReply reply;
                try
                {
                    reply = await brain.RespondAsync(request, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                Write(o =>
                {
                    o.WriteLine();
                    o.WriteLine(reply.Failed ? $"JARVIS (error): {reply.Text}" : $"JARVIS: {reply.Text}");
                    var shown = request.Length > 50 ? request[..50] + "…" : request;
                    if (reply.Model is not null)
                    {
                        o.WriteLine($"  [model: {reply.Model}; tool calls: {reply.ToolCallsHandled}]");
                    }

                    o.WriteLine($"  [request: {shown}]");
                });
            });
        }

        // Shutdown: nothing new is accepted. A prompt nobody can answer any more is denied, running commands get a bounded time to
        // finish, and then the rest is cancelled. Durable approvals and protected actions are not touched by this.
        approvals?.Close();
        if (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await scheduler.WhenIdleAsync().WaitAsync(ShutdownWait);
            }
            catch (TimeoutException)
            {
            }
        }

        await scheduler.StopAsync();
        Write(o => o.WriteLine("Goodbye."));
    }
}
