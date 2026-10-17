using System.Diagnostics.CodeAnalysis;

namespace Jarvis.Infrastructure.Llm;

public enum LlmProvider
{
    Groq,
    Gemini,
    OpenRouter,
    Cerebras,
    Cloudflare,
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

    public const string CerebrasApiKeyVariable = "CEREBRAS_API_KEY";

    public const string CerebrasModelVariable = "JARVIS_CEREBRAS_MODEL";

    public const string DefaultCerebrasModel = "gpt-oss-120b";

    public const string DefaultCerebrasBaseUrl = "https://api.cerebras.ai/v1";

    public const string CloudflareAccountVariable = "CLOUDFLARE_ACCOUNT_ID";

    public const string CloudflareTokenVariable = "CLOUDFLARE_API_TOKEN";

    public const string CloudflareModelVariable = "JARVIS_CLOUDFLARE_MODEL";

    /// <summary>Workers AI: free daily allowance, 131k context, function calling (verified in Cloudflare's model catalog).</summary>
    public const string DefaultCloudflareModel = "@cf/zai-org/glm-4.7-flash";

    /// <summary>Set to 1 to let the OpenRouter provider use a model that is not free. Without it a paid model is never used.</summary>
    public const string AllowPaidVariable = "JARVIS_OPENROUTER_ALLOW_PAID";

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

    public static readonly string[] KnownProviders = ["groq", "cerebras", "cloudflare", "gemini", "openrouter"];

    public const string ProviderChainVariable = "JARVIS_LLM_PROVIDER_CHAIN";

    /// <summary>
    /// The providers to use, in order. JARVIS_LLM_PROVIDER_CHAIN (for example "groq,gemini,openrouter") names them explicitly and every
    /// one must be configured. Otherwise an explicit JARVIS_LLM_PROVIDER means exactly that one provider with no fallback. With neither,
    /// the default chain is groq, gemini, openrouter, using whichever of them has a key.
    /// </summary>
    public static bool TryLoadChain(Func<string, string?> getEnvironmentVariable, [NotNullWhen(true)] out IReadOnlyList<LlmSettings>? chain, out string error)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        getEnvironmentVariable = Unwrapped(getEnvironmentVariable);
        var chainText = getEnvironmentVariable(ProviderChainVariable)?.Trim();
        var single = getEnvironmentVariable(ProviderVariable)?.Trim();

        if (string.IsNullOrEmpty(chainText) && !string.IsNullOrEmpty(single))
        {
            if (TryLoadSelected(getEnvironmentVariable, out var chosen, out error))
            {
                chain = [chosen];
                return true;
            }

            chain = null;
            return false;
        }

        var explicitChain = !string.IsNullOrEmpty(chainText);
        var names = explicitChain ? chainText!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : ["groq", "cerebras", "cloudflare", "gemini", "openrouter"];
        var found = new List<LlmSettings>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (!seen.Add(name))
            {
                continue;
            }

            if (!KnownProviders.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                chain = null;
                error = $"{ProviderChainVariable} may only contain {string.Join(", ", KnownProviders)}.";
                return false;
            }

            var providerName = name;
            if (TryLoadSelected(key => key == ProviderVariable ? providerName : getEnvironmentVariable(key), out var settings, out var problem))
            {
                found.Add(settings);
            }
            else if (explicitChain)
            {
                chain = null;
                error = problem;
                return false;
            }
        }

        if (found.Count == 0)
        {
            // Nothing is configured: report the default provider's message, which names the variable to set.
            TryLoadSelected(getEnvironmentVariable, out _, out error);
            chain = null;
            return false;
        }

        chain = found;
        error = string.Empty;
        return true;
    }

    /// <summary>Loads the settings of the provider chosen by JARVIS_LLM_PROVIDER. Unknown values are a clear configuration error.</summary>
    public static bool TryLoadSelected(Func<string, string?> getEnvironmentVariable, [NotNullWhen(true)] out LlmSettings? settings, out string error)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        getEnvironmentVariable = Unwrapped(getEnvironmentVariable);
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

        if (string.Equals(provider, "cerebras", StringComparison.OrdinalIgnoreCase))
        {
            var cerebrasKey = getEnvironmentVariable(CerebrasApiKeyVariable)?.Trim();
            if (string.IsNullOrEmpty(cerebrasKey))
            {
                settings = null;
                error = $"{CerebrasApiKeyVariable} is not set.";
                return false;
            }

            var cerebrasModel = getEnvironmentVariable(CerebrasModelVariable)?.Trim();
            settings = new LlmSettings(cerebrasKey, string.IsNullOrEmpty(cerebrasModel) ? DefaultCerebrasModel : cerebrasModel, DefaultCerebrasBaseUrl, LlmProvider.Cerebras);
            error = string.Empty;
            return true;
        }

        if (string.Equals(provider, "cloudflare", StringComparison.OrdinalIgnoreCase))
        {
            var account = getEnvironmentVariable(CloudflareAccountVariable)?.Trim();
            var token = getEnvironmentVariable(CloudflareTokenVariable)?.Trim();
            if (string.IsNullOrEmpty(account) || string.IsNullOrEmpty(token))
            {
                settings = null;
                error = $"{CloudflareAccountVariable} and {CloudflareTokenVariable} must both be set.";
                return false;
            }

            // The account id goes into the URL path: only a plain id (letters and digits) is accepted.
            if (!account.All(char.IsAsciiLetterOrDigit))
            {
                settings = null;
                error = $"{CloudflareAccountVariable} is not a valid account id.";
                return false;
            }

            var cloudflareModel = getEnvironmentVariable(CloudflareModelVariable)?.Trim();
            settings = new LlmSettings(
                token, string.IsNullOrEmpty(cloudflareModel) ? DefaultCloudflareModel : cloudflareModel,
                $"https://api.cloudflare.com/client/v4/accounts/{account}/ai/v1", LlmProvider.Cloudflare);
            error = string.Empty;
            return true;
        }

        settings = null;
        error = $"{ProviderVariable} must be one of {string.Join(", ", KnownProviders)}.";
        return false;
    }

    /// <summary>
    /// A value pasted from an example often keeps its placeholder brackets or quotes (&lt;token&gt;, "token"). One wrapping pair is
    /// removed so the setting works instead of failing as a bad key; the value itself is never logged either way.
    /// </summary>
    private static Func<string, string?> Unwrapped(Func<string, string?> get) => name =>
    {
        var value = get(name)?.Trim();
        if (value is { Length: >= 2 } && (value[0], value[^1]) is ('<', '>') or ('"', '"') or ('\'', '\''))
        {
            value = value[1..^1].Trim();
        }

        return value;
    };

    public static bool IsFreeOpenRouterModel(string model) =>
        model.Equals(DefaultModel, StringComparison.OrdinalIgnoreCase) || model.EndsWith(":free", StringComparison.OrdinalIgnoreCase);

    public static bool TryLoad(Func<string, string?> getEnvironmentVariable, [NotNullWhen(true)] out LlmSettings? settings, out string error)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        getEnvironmentVariable = Unwrapped(getEnvironmentVariable);
        var key = getEnvironmentVariable(ApiKeyVariable)?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            settings = null;
            error = $"{ApiKeyVariable} is not set. Set it in your Windows environment, restart the terminal, and try again.";
            return false;
        }

        var model = getEnvironmentVariable(ModelVariable)?.Trim();
        var chosen = string.IsNullOrEmpty(model) ? DefaultModel : model;
        if (!IsFreeOpenRouterModel(chosen) && getEnvironmentVariable(AllowPaidVariable)?.Trim() != "1")
        {
            // No surprise billing: a model that is not free is never used unless the owner opted in explicitly.
            settings = null;
            error = $"{ModelVariable} is not a free OpenRouter model (it must end in :free or be openrouter/free); set {AllowPaidVariable}=1 to allow a paid model.";
            return false;
        }

        settings = new LlmSettings(key, chosen, DefaultBaseUrl);
        error = string.Empty;
        return true;
    }

    public override string ToString() => $"LlmSettings {{ Provider = {Provider}, Model = {Model}, BaseUrl = {BaseUrl}, ApiKey = (hidden) }}";
}
