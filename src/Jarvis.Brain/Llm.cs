namespace Jarvis.Brain;

public enum ChatRole
{
    System,
    User,
    Assistant,
    Tool,
}

/// <summary>A tool call as the model produced it. The model is untrusted input: nothing here is validated yet.</summary>
public sealed record ToolCall(string Id, string Name, string ArgumentsJson);

public sealed record ChatMessage(ChatRole Role, string? Content, IReadOnlyList<ToolCall>? ToolCalls = null, string? ToolCallId = null);

/// <summary>What the model answered: text, tool calls, or both. <see cref="Model"/> is the model that actually answered, when reported.</summary>
public sealed record LlmResponse(string? Content, IReadOnlyList<ToolCall> ToolCalls, string? Model = null);

/// <summary>A tool the model may request. The model sees only the name, description and parameter schema, never the safety class.</summary>
public sealed record LlmToolDefinition(string Name, string Description, string ParametersSchemaJson);

/// <summary>A recoverable LLM failure with a message safe to show the user (it never contains secrets).</summary>
public sealed class LlmException(string message) : Exception(message);

/// <summary>
/// The language-model boundary. A provider (OpenRouter today) implements it; the Brain depends only on this, so the provider can be
/// replaced without touching the Brain or the tools.
/// </summary>
public interface ILlmClient
{
    Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default);
}
