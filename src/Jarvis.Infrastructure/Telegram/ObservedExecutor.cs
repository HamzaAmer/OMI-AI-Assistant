using Jarvis.Brain;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Telegram;

/// <summary>
/// Passes every approved call straight to the real protected executor, unchanged, and then tells a listener what came back. Telegram
/// uses it only to show the owner a plain outcome in the approval message. It decides nothing and changes no behavior.
/// </summary>
public sealed class ObservedExecutor(IReversibleActionExecutor inner) : IReversibleActionExecutor
{
    public event Func<string, ToolArguments, ToolResult, Task>? Executed;

    public async Task<ToolResult> ExecuteAsync(string toolName, ToolArguments approvedArguments, CancellationToken cancellationToken = default)
    {
        var result = await inner.ExecuteAsync(toolName, approvedArguments, cancellationToken);
        if (Executed is { } handlers)
        {
            foreach (var handler in handlers.GetInvocationList().Cast<Func<string, ToolArguments, ToolResult, Task>>())
            {
                try
                {
                    await handler(toolName, approvedArguments, result);
                }
                catch (Exception)
                {
                    // A presentation failure must never change the outcome of an executed action.
                }
            }
        }

        return result;
    }
}
