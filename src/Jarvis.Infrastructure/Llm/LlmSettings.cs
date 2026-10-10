using System.Diagnostics.CodeAnalysis;

namespace Jarvis.Infrastructure.Llm;

/// <summary>
/// OpenRouter settings read from the environment: the key only from OPENROUTER_API_KEY, the model optionally from JARVIS_LLM_MODEL
/// (default openrouter/free). The key is never printed: <see cref="ToString"/> hides it.
/// </summary>
public sealed record LlmSettings
{
    public const string ApiKeyVariable = "OPENROUTER_API_KEY";

    public const string ModelVariable = "JARVIS_LLM_MODEL";

    public const string DefaultModel = "openrouter/free";

    public const string DefaultBaseUrl = "https://openrouter.ai/api/v1";

    private LlmSettings(string apiKey, string model, string baseUrl)
    {
        ApiKey = apiKey;
        Model = model;
        BaseUrl = baseUrl;
    }

    public string ApiKey { get; }

    public string Model { get; }

    public string BaseUrl { get; }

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

    public override string ToString() => $"LlmSettings {{ Model = {Model}, BaseUrl = {BaseUrl}, ApiKey = (hidden) }}";
}
