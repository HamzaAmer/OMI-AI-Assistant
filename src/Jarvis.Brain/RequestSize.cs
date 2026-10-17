namespace Jarvis.Brain;

/// <summary>A cheap, provider-neutral estimate of how big a model request is (characters per token is about 3 for Arabic and JSON). Counts only.</summary>
public static class RequestSize
{
    public const int CharactersPerToken = 3;

    public static int Tokens(IReadOnlyList<ChatMessage> messages) =>
        messages.Sum(m => (m.Content?.Length ?? 0) + (m.ToolCalls?.Sum(c => c.Name.Length + c.ArgumentsJson.Length) ?? 0)) / CharactersPerToken + 4 * messages.Count;

    public static int SchemaTokens(IReadOnlyList<LlmToolDefinition> tools) =>
        tools.Sum(t => t.Name.Length + t.Description.Length + t.ParametersSchemaJson.Length) / CharactersPerToken;

    public static int Tokens(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools) => Tokens(messages) + SchemaTokens(tools);
}
