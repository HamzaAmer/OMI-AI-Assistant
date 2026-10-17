namespace Jarvis.Infrastructure.Llm;

/// <summary>
/// What a configured provider and model can do, as technical facts the chain may act on (never quotas or prices, which change and
/// belong in documentation). Simple and static: no discovery, no probing. A request that needs tools is not sent to a provider that
/// cannot call them, and one larger than the context is not sent to a provider that cannot hold it.
/// </summary>
public sealed record LlmProviderCapabilities(
    string ProviderId,
    string ModelId,
    bool SupportsTools,
    bool SupportsStructuredOutput,
    bool SupportsStreaming,
    int ApproxContextTokens,
    bool FreeTier,
    bool KnowledgeOnly,
    bool AgentSuitable)
{
    public static LlmProviderCapabilities For(LlmSettings settings) => settings.Provider switch
    {
        LlmProvider.Groq => new("groq", settings.Model, true, true, true, 131_072, true, false, true),

        // Cerebras documents an 8k context cap on its free tier: large requests skip it instead of failing on it.
        LlmProvider.Cerebras => new("cerebras", settings.Model, true, true, true, 8_192, true, false, false),

        // The default model's 131k context and function calling are verified in Cloudflare's model catalog; another model is assumed smaller.
        LlmProvider.Cloudflare => settings.Model == LlmSettings.DefaultCloudflareModel
            ? new("cloudflare", settings.Model, true, true, true, 131_072, true, false, true)
            : new("cloudflare", settings.Model, true, false, true, 32_768, true, false, false),

        LlmProvider.Gemini => new("gemini", settings.Model, true, true, true, 1_000_000, true, false, true),

        // openrouter/free picks a free model per request (capability-filtered), so its quality and latency vary: a fallback, not an agent's base.
        _ => new("openrouter", settings.Model, true, true, true, 32_768, LlmSettings.IsFreeOpenRouterModel(settings.Model), false, false),
    };
}
