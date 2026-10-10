using Jarvis.Brain;

namespace Jarvis.Infrastructure.Llm;

/// <summary>Chooses the concrete <see cref="ILlmClient"/> for the configured provider. Only the Host composition uses it.</summary>
public static class LlmClientFactory
{
    public static ILlmClient Create(HttpClient http, LlmSettings settings) => settings.Provider switch
    {
        LlmProvider.Groq => new GroqLlmClient(http, settings),
        LlmProvider.Gemini => new GeminiLlmClient(http, settings),
        _ => new OpenRouterLlmClient(http, settings),
    };
}
