using System.Diagnostics;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.Llm;

/// <summary>One configured provider in a failover chain.</summary>
public sealed record LlmProviderEntry(string Name, ILlmClient Client);

/// <summary>A sanitized record of one call: which provider was asked first, why it failed (a class, never a message), who answered.</summary>
public sealed record LlmCallDiagnostics(string Requested, string? FailureClass, string? Fallback, string? Final, long ElapsedMilliseconds, string? Detail = null);

/// <summary>
/// One <see cref="ILlmClient"/> for the Brain that is really an ordered chain of providers. Failover is decided per call, never per
/// process: a call that finds a provider rate limited, down or slow asks the next provider, and the next call starts from the first
/// provider again. It only ever repeats an inference that produced nothing: the Brain acts on a response only after receiving it whole,
/// so a failed call has executed nothing and asking another provider cannot repeat a side effect. Configuration failures (a bad key, a
/// rejected request) are never hidden by a fallback.
///
/// To avoid a storm when a provider is throttled, each provider also has a small concurrency bound and, after a transient failure, a
/// short rest during which calls skip it instead of failing on it one by one.
/// </summary>
public sealed class FailoverLlmClient : ILlmClient
{
    public const string AllUnavailableMessage = "JARVIS is temporarily unable to reach an AI provider. Try again shortly.";

    private readonly IReadOnlyList<LlmProviderEntry> _chain;
    private readonly Dictionary<string, SemaphoreSlim> _gates;
    private readonly Dictionary<string, long> _restingUntil = [];
    private readonly TimeSpan _rest;
    private readonly Action<LlmCallDiagnostics>? _diagnostics;
    private readonly object _gate = new();

    public FailoverLlmClient(IReadOnlyList<LlmProviderEntry> chain, int perProviderConcurrency = 2, TimeSpan? rest = null, Action<LlmCallDiagnostics>? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.Count == 0)
        {
            throw new ArgumentException("At least one provider is required.", nameof(chain));
        }

        _chain = chain;
        _gates = chain.ToDictionary(p => p.Name, _ => new SemaphoreSlim(perProviderConcurrency, perProviderConcurrency), StringComparer.Ordinal);
        _rest = rest ?? TimeSpan.FromSeconds(5);
        _diagnostics = diagnostics;
    }

    public async Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        string? firstFailure = null;
        string? fallback = null;
        string? detail = null;
        for (var i = 0; i < _chain.Count; i++)
        {
            var provider = _chain[i];
            var last = i == _chain.Count - 1;
            if (IsResting(provider.Name) && !last)
            {
                firstFailure ??= "resting";
                continue;
            }

            await _gates[provider.Name].WaitAsync(cancellationToken);
            try
            {
                var response = await provider.Client.CompleteAsync(messages, tools, cancellationToken);
                Report(new LlmCallDiagnostics(_chain[0].Name, firstFailure, fallback, provider.Name, clock.ElapsedMilliseconds, detail));
                return response;
            }
            catch (LlmException failure) when (failure.Kind is LlmFailureKind.Transient or LlmFailureKind.Protocol)
            {
                // Nothing was executed for this call, so another provider may try. A transient failure also lets the provider rest briefly.
                if (failure.Kind == LlmFailureKind.Transient)
                {
                    Rest(provider.Name);
                }

                firstFailure ??= failure.Kind.ToString().ToLowerInvariant();
                detail ??= failure.Detail;
                fallback = i + 1 < _chain.Count ? _chain[i + 1].Name : fallback;
            }
            finally
            {
                _gates[provider.Name].Release();
            }
        }

        Report(new LlmCallDiagnostics(_chain[0].Name, firstFailure ?? "unavailable", fallback, null, clock.ElapsedMilliseconds, detail));
        throw new LlmException(AllUnavailableMessage, LlmFailureKind.Transient);
    }

    private bool IsResting(string provider)
    {
        lock (_gate)
        {
            return _restingUntil.TryGetValue(provider, out var until) && Environment.TickCount64 < until;
        }
    }

    private void Rest(string provider)
    {
        if (_rest <= TimeSpan.Zero)
        {
            return;
        }

        lock (_gate)
        {
            _restingUntil[provider] = Environment.TickCount64 + (long)_rest.TotalMilliseconds;
        }
    }

    private void Report(LlmCallDiagnostics diagnostics)
    {
        // Only the chain's own names, a failure class and a time: never keys, URLs or conversation text.
        if (diagnostics.FailureClass is not null || diagnostics.Final != _chain[0].Name)
        {
            try
            {
                _diagnostics?.Invoke(diagnostics);
            }
            catch (Exception)
            {
                // Diagnostics must never change the result of a call.
            }
        }
    }
}
