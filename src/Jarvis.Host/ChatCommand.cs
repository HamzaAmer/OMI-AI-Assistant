using Jarvis.Brain;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Host;

/// <summary>The interactive local chat: the same Brain and tools any other transport (Telegram later) will use.</summary>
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
        if (!LlmSettings.TryLoadSelected(getEnvironmentVariable, out var settings, out var problem))
        {
            error.WriteLine(problem);
            return 1;
        }

        var brain = new BrainService(createLlm(settings), WindowsTools.CreateRegistry(systemStatus, createReversibleActions()), new ConsoleApprovalGate(input, output));
        await ChatLoop.RunAsync(brain, settings.Model, input, output, cancellationToken);
        return 0;
    }
}

public static class ChatLoop
{
    public static async Task RunAsync(BrainService brain, string configuredModel, TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        output.WriteLine("JARVIS v0.1 — Interactive");
        output.WriteLine($"Model: {configuredModel}");
        output.WriteLine("Type 'exit' to quit.");

        while (true)
        {
            output.WriteLine();
            output.Write("User: ");
            var line = input.ReadLine();
            if (line is null || string.Equals(line.Trim(), "exit", StringComparison.OrdinalIgnoreCase))
            {
                output.WriteLine("Goodbye.");
                return;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var reply = await brain.RespondAsync(line, cancellationToken);
            output.WriteLine();
            output.WriteLine(reply.Failed ? $"JARVIS (error): {reply.Text}" : $"JARVIS: {reply.Text}");
            if (reply.Model is not null)
            {
                output.WriteLine($"  [model: {reply.Model}; tool calls: {reply.ToolCallsHandled}]");
            }
        }
    }
}
