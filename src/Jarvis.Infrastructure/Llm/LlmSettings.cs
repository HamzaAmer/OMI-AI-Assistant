using System.Diagnostics.CodeAnalysis;

namespace Jarvis.Infrastructure.Llm;

public enum LlmProvider
{
    Groq,
    Gemini,
    OpenRouter,
}

/// <summary>
/// LLM settings read from the environment. <see cref="TryLoadSelected"/> picks the provider from JARVIS_LLM_PROVIDER (groq by
/// default): Groq uses GROQ_API_KEY and JARVIS_GROQ_MODEL; Gemini uses GEMINI_API_KEY and JARVIS_GEMINI_MODEL; OpenRouter uses OPENROUTER_API_KEY and JARVIS_LLM_MODEL (default
/// openrouter/free). The key is never printed: <see cref="ToString"/> hides it.
/// </summary>
public sealed record LlmSettings
{
    public const string ApiKeyVariable = "OPENROUTER_API_KEY";

    public const string ModelVariable = "JARVIS_LLM_MODEL";

    public const string DefaultModel = "openrouter/free";

    public const string DefaultBaseUrl = "https://openrouter.ai/api/v1";

    public const string ProviderVariable = "JARVIS_LLM_PROVIDER";

    public const string GroqApiKeyVariable = "GROQ_API_KEY";

    public const string GroqModelVariable = "JARVIS_GROQ_MODEL";

    public const string DefaultGroqModel = "openai/gpt-oss-120b";

    public const string DefaultGroqBaseUrl = "https://api.groq.com/openai/v1";

    public const string GeminiApiKeyVariable = "GEMINI_API_KEY";

    public const string GeminiModelVariable = "JARVIS_GEMINI_MODEL";

    public const string DefaultGeminiModel = "gemini-flash-latest";

    public const string DefaultGeminiBaseUrl = "https://generativelanguage.googleapis.com/v1beta";

    private LlmSettings(string apiKey, string model, string baseUrl, LlmProvider provider = LlmProvider.OpenRouter)
    {
        Provider = provider;
        ApiKey = apiKey;
        Model = model;
        BaseUrl = baseUrl;
    }

    public LlmProvider Provider { get; }

    public string ApiKey { get; }

    public string Model { get; }

    public string BaseUrl { get; }

    /// <summary>Loads the settings of the provider chosen by JARVIS_LLM_PROVIDER. Unknown values are a clear configuration error.</summary>
    public static bool TryLoadSelected(Func<string, string?> getEnvironmentVariable, [NotNullWhen(true)] out LlmSettings? settings, out string error)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        var provider = getEnvironmentVariable(ProviderVariable)?.Trim();
        if (string.IsNullOrEmpty(provider) || string.Equals(provider, "groq", StringComparison.OrdinalIgnoreCase))
        {
            var key = getEnvironmentVariable(GroqApiKeyVariable)?.Trim();
            if (string.IsNullOrEmpty(key))
            {
                settings = null;
                error = $"{GroqApiKeyVariable} is not set. Set it in your Windows environment, restart the terminal, and try again (or set {ProviderVariable} to gemini or openrouter).";
                return false;
            }

            var model = getEnvironmentVariable(GroqModelVariable)?.Trim();
            settings = new LlmSettings(key, string.IsNullOrEmpty(model) ? DefaultGroqModel : model, DefaultGroqBaseUrl, LlmProvider.Groq);
            error = string.Empty;
            return true;
        }

        if (string.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            var geminiKey = getEnvironmentVariable(GeminiApiKeyVariable)?.Trim();
            if (string.IsNullOrEmpty(geminiKey))
            {
                settings = null;
                error = $"{GeminiApiKeyVariable} is not set. Set it in your Windows environment, restart the terminal, and try again.";
                return false;
            }

            var geminiModel = getEnvironmentVariable(GeminiModelVariable)?.Trim();
            settings = new LlmSettings(geminiKey, string.IsNullOrEmpty(geminiModel) ? DefaultGeminiModel : geminiModel, DefaultGeminiBaseUrl, LlmProvider.Gemini);
            error = string.Empty;
            return true;
        }

        if (string.Equals(provider, "openrouter", StringComparison.OrdinalIgnoreCase))
        {
            return TryLoad(getEnvironmentVariable, out settings, out error);
        }

        settings = null;
        error = $"{ProviderVariable} must be 'groq', 'gemini' or 'openrouter'.";
        return false;
    }

    public static bool TryLoad(Func<string, string?> getEnvironmentVariable, [NotNullWhen(true)] out LlmSettings? settings, out string error)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        var key = getEnvironmentVariable(ApiKeyVariable)?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            settings = null;
            error = $"{ApiKeyVariable} is not set. Set it in your Windows environment, restart the terminal, and try again.";
            return false;
        }

        var model = getEnvironmentVariable(ModelVariable)?.Trim();
        settings = new LlmSettings(key, string.IsNullOrEmpty(model) ? DefaultModel : model, DefaultBaseUrl);
        error = string.Empty;
        return true;
    }

    public override string ToString() => $"LlmSettings {{ Provider = {Provider}, Model = {Model}, BaseUrl = {BaseUrl}, ApiKey = (hidden) }}";
}
