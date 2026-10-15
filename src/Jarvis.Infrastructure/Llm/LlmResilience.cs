using System.Text.Json;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.Llm;

/// <summary>
/// A request JARVIS itself cannot build is a JARVIS defect, not a provider problem: it is classified as such so the chain does not
/// spend three providers (and the owner's quota) repeating it.
/// </summary>
internal static class LlmRequestGuard
{
    public static string Build(Func<string> build)
    {
        try
        {
            return build();
        }
        catch (Exception failure) when (failure is JsonException or ArgumentException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw new LlmException("JARVIS could not build the model request.", LlmFailureKind.Permanent)
            {
                Category = LlmFailureCategory.InvalidAdapterRequest,
                Detail = failure.GetType().Name,
            };
        }
    }
}

/// <summary>
/// Wraps a lone provider (no chain) so its failures are reported with the same sanitized diagnostics line as a chain's: provider,
/// failure category, safe status, time. It changes nothing about the call; the exception passes through untouched.
/// </summary>
public sealed class DiagnosticLlmClient(string provider, ILlmClient inner, Action<LlmCallDiagnostics> report) : ILlmClient
{
    public async Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return await inner.CompleteAsync(messages, tools, cancellationToken);
        }
        catch (LlmException failure)
        {
            Safely(new LlmCallDiagnostics(provider, FailoverLlmClient.ClassOf(failure), null, null, clock.ElapsedMilliseconds, failure.Detail));
            throw;
        }
    }

    private void Safely(LlmCallDiagnostics diagnostics)
    {
        try
        {
            report(diagnostics);
        }
        catch (Exception)
        {
            // Diagnostics must never change the result of a call.
        }
    }
}
