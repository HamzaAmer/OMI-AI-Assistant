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
        void Report(LlmCallDiagnostics d) => log?.Invoke(
            $"LLM {d.Requested}: {d.FailureClass ?? "ok"}{(d.Detail is null ? string.Empty : " [" + d.Detail + "]")}{(d.Fallback is null ? string.Empty : " -> " + d.Fallback)}; answered by {d.Final ?? "none"} in {d.ElapsedMilliseconds} ms");

        if (chain.Count == 1)
        {
            return new DiagnosticLlmClient(chain[0].Provider.ToString().ToLowerInvariant(), create(chain[0]), Report);
        }

        return new FailoverLlmClient(
            [.. chain.Select(s => new LlmProviderEntry(s.Provider.ToString().ToLowerInvariant(), create(s)))],
            diagnostics: Report);
    }

    public static ILlmClient Create(HttpClient http, LlmSettings settings) => settings.Provider switch
    {
        LlmProvider.Groq => new GroqLlmClient(http, settings),
        LlmProvider.Gemini => new GeminiLlmClient(http, settings),
        _ => new OpenRouterLlmClient(http, settings),
    };
}
