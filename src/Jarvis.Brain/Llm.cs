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

/// <summary>
/// What kind of failure an LLM call had. It lets a resilience layer decide, without reading messages, whether another provider may be
/// asked: only a transient provider problem or an unusable answer is worth a second provider; configuration problems are never hidden.
/// </summary>
public enum LlmFailureKind
{
    /// <summary>Not classified. Never retried elsewhere.</summary>
    Unknown,

    /// <summary>The provider is busy, rate limited, down or slow: another provider may answer.</summary>
    Transient,

    /// <summary>A key, access or request problem that asking again or elsewhere would only hide.</summary>
    Permanent,

    /// <summary>The provider answered but with nothing usable (malformed tool call, empty answer). Nothing was executed.</summary>
    Protocol,
}

/// <summary>A recoverable LLM failure with a message safe to show the user (it never contains secrets).</summary>
public sealed class LlmException(string message, LlmFailureKind kind = LlmFailureKind.Unknown) : Exception(message)
{
    public LlmFailureKind Kind { get; } = kind;

    /// <summary>Sanitized provider detail for internal diagnostics only. It is never part of <see cref="Exception.Message"/>, which may reach the owner.</summary>
    public string? Detail { get; init; }
}

/// <summary>
/// The language-model boundary. A provider (OpenRouter today) implements it; the Brain depends only on this, so the provider can be
/// replaced without touching the Brain or the tools.
/// </summary>
public interface ILlmClient
{
    Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default);
}
