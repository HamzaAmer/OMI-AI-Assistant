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
    private int _failing;

    public async Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var shape = (Tools: tools.Count, ApproxTokens: Jarvis.Brain.RequestSize.Tokens(messages, tools));
        try
        {
            var response = await inner.CompleteAsync(messages, tools, cancellationToken);
            if (Interlocked.Exchange(ref _failing, 0) == 1)
            {
                // The first clean answer after a failure is reported once, so a status built from these lines recovers.
                Safely(new LlmCallDiagnostics(provider, null, null, provider, clock.ElapsedMilliseconds) { Tools = shape.Tools, ApproxTokens = shape.ApproxTokens });
            }

            return response;
        }
        catch (LlmException failure)
        {
            Interlocked.Exchange(ref _failing, 1);
            Safely(new LlmCallDiagnostics(provider, FailoverLlmClient.ClassOf(failure), null, null, clock.ElapsedMilliseconds, failure.Detail) { Tools = shape.Tools, ApproxTokens = shape.ApproxTokens });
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
