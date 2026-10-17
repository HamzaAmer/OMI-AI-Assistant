using Jarvis.Brain;

namespace Jarvis.Infrastructure.Llm;

/// <summary>Groq: the OpenAI-compatible client with Groq's name and key variable (its free tier caps tokens per minute).</summary>
public sealed class GroqLlmClient(HttpClient http, LlmSettings settings, TimeSpan? requestTimeout = null)
    : OpenAiCompatibleLlmClient(http, settings, "Groq", LlmSettings.GroqApiKeyVariable, requestTimeout);
