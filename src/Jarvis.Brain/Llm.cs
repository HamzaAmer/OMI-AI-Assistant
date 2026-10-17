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

    /// <summary>
    /// The provider refused this one request while its credentials and service are fine (a 4xx that is not about the key or the rate):
    /// the same valid request may well succeed on another provider, so the chain continues.
    /// </summary>
    Rejected,
}

/// <summary>
/// Why a model call failed, decided from HTTP status and transport state at the adapter, never from wording. Fallback policy and
/// diagnostics use this; the owner never sees it. Names are provider-neutral.
/// </summary>
public enum LlmFailureCategory
{
    Unknown,
    AuthenticationFailed,
    ConfigurationMissing,
    RateLimited,
    NetworkUnavailable,
    Timeout,
    ProviderUnavailable,
    ModelUnavailable,
    RequestRejected,

    /// <summary>JARVIS itself could not build a valid request for the provider. Sending it elsewhere would only repeat the defect.</summary>
    InvalidAdapterRequest,
    ContentPolicyRejected,
    MalformedResponse,
    Cancelled,
}

/// <summary>
/// A recoverable LLM failure. Its message is for engineering diagnostics only: provider-specific wording (a provider name, a key
/// variable) must never be forwarded to the owner, so the Brain answers with its own provider-neutral sentence.
/// </summary>
public sealed class LlmException(string message, LlmFailureKind kind = LlmFailureKind.Unknown) : Exception(message)
{
    public LlmFailureKind Kind { get; } = kind;

    /// <summary>The structured reason (for fallback decisions and sanitized diagnostics). Never shown to the owner.</summary>
    public LlmFailureCategory Category { get; init; }

    /// <summary>Sanitized provider detail for internal diagnostics only. It is never part of <see cref="Exception.Message"/>, which may reach the owner.</summary>
    public string? Detail { get; init; }

    /// <summary>How long the provider asked callers to wait (a Retry-After on a rate limit), if it said.</summary>
    public TimeSpan? RetryAfter { get; set; }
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
