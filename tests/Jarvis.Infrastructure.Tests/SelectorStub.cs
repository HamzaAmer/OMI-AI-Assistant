using Jarvis.Brain;

namespace Jarvis.Infrastructure.Tests;

/// <summary>Scripted fake models answer the Brain's Stage-1 tool-family selector (a separate, tiny request) without spending a script step.</summary>
internal static class SelectorStub
{
    public static bool IsSelector(IReadOnlyList<ChatMessage> messages) =>
        messages.Count == 2 && messages[0].Role == ChatRole.System && messages[0].Content!.StartsWith("Decide which tool families", StringComparison.Ordinal);

    public static readonly LlmResponse Answer = new("{\"needs_tools\": true, \"families\": [\"files\"]}", [], "t/model");
}
