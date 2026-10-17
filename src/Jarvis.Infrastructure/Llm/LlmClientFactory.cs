using Jarvis.Brain;

namespace Jarvis.Infrastructure.Llm;

/// <summary>Chooses the concrete <see cref="ILlmClient"/> for the configured provider. Only the Host composition uses it.</summary>
public static class LlmClientFactory
{
    /// <summary>
    /// One client for a provider chain. A single provider is used as is (no fallback). With several, calls fail over in order, per call;
    /// <paramref name="log"/> receives sanitized one-line diagnostics (provider names, failure class, time; never keys or conversation).
    /// </summary>
    public static ILlmClient CreateChain(IReadOnlyList<LlmSettings> chain, Func<LlmSettings, ILlmClient> create, Action<string>? log = null)
    {
        // The line carries the provider, the failure category, a numeric HTTP status if there is one, the fallback and the time:
        // never the provider's own message, a key or a prompt.
        static string Status(string? detail)
        {
            var match = detail is null ? null : System.Text.RegularExpressions.Regex.Match(detail, "[1-5][0-9][0-9]");
            return match is { Success: true } ? " [" + match.Value + "]" : string.Empty;
        }

        void Report(LlmCallDiagnostics d) => log?.Invoke(
            $"LLM {d.Requested}: {d.FailureClass ?? "ok"}{Status(d.Detail)}{(d.Fallback is null ? string.Empty : " -> " + d.Fallback)}; answered by {d.Final ?? "none"} in {d.ElapsedMilliseconds} ms tools={d.Tools} input_tok~{d.ApproxTokens}");

        if (chain.Count == 1)
        {
            return new DiagnosticLlmClient(chain[0].Provider.ToString().ToLowerInvariant(), create(chain[0]), Report);
        }

        return new FailoverLlmClient(
            [.. chain.Select(s => new LlmProviderEntry(s.Provider.ToString().ToLowerInvariant(), create(s), LlmProviderCapabilities.For(s)))],
            diagnostics: Report);
    }

    public static ILlmClient Create(HttpClient http, LlmSettings settings) => settings.Provider switch
    {
        LlmProvider.Groq => new GroqLlmClient(http, settings),
        LlmProvider.Gemini => new GeminiLlmClient(http, settings),
        LlmProvider.Cerebras => new OpenAiCompatibleLlmClient(http, settings, "Cerebras", LlmSettings.CerebrasApiKeyVariable),
        LlmProvider.Cloudflare => new OpenAiCompatibleLlmClient(http, settings, "Cloudflare", LlmSettings.CloudflareTokenVariable),
        _ => new OpenRouterLlmClient(http, settings),
    };
}
