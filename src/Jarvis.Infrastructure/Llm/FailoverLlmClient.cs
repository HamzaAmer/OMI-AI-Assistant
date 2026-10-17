using System.Diagnostics;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.Llm;

/// <summary>One configured provider in a failover chain.</summary>
public sealed record LlmProviderEntry(string Name, ILlmClient Client, LlmProviderCapabilities? Capabilities = null);

/// <summary>A sanitized record of one call: which provider was asked first, why it failed (a class, never a message), who answered.</summary>
public sealed record LlmCallDiagnostics(string Requested, string? FailureClass, string? Fallback, string? Final, long ElapsedMilliseconds, string? Detail = null)
{
    /// <summary>The request shape (counts only): tools offered and the approximate input tokens.</summary>
    public int Tools { get; init; }

    public int ApproxTokens { get; init; }
}

/// <summary>
/// One <see cref="ILlmClient"/> for the Brain that is really an ordered chain of providers. Failover is decided per call, never per
/// process: a call that finds a provider rate limited, down or slow asks the next provider, and the next call starts from the first
/// provider again. It only ever repeats an inference that produced nothing: the Brain acts on a response only after receiving it whole,
/// so a failed call has executed nothing and asking another provider cannot repeat a side effect. Configuration failures (a bad key, a request JARVIS could
/// not build) are never hidden by a fallback; a provider merely refusing one request is not one of them.
///
/// To avoid a storm when a provider is throttled, each provider also has a small concurrency bound and, after a transient failure, a
/// short rest during which calls skip it instead of failing on it one by one.
/// </summary>
public sealed class FailoverLlmClient : ILlmClient
{
    public const string AllUnavailableMessage = "JARVIS is temporarily unable to reach an AI provider. Try again shortly.";

    /// <summary>The longest one provider may take for one call before the next is asked. A slow provider is a failed provider.</summary>
    public static readonly TimeSpan DefaultProviderBudget = TimeSpan.FromSeconds(10);

    /// <summary>The longest the whole chain may take for one call (one model turn, so each continuation after a tool has its own).</summary>
    public static readonly TimeSpan DefaultChainBudget = TimeSpan.FromSeconds(25);

    /// <summary>Cooldown never grows beyond this: a provider is only ever set aside, never disabled.</summary>
    public static readonly TimeSpan MaxRest = TimeSpan.FromSeconds(60);

    private readonly IReadOnlyList<LlmProviderEntry> _chain;
    private readonly Dictionary<string, SemaphoreSlim> _gates;
    private readonly Dictionary<string, (long Until, int Failures)> _health = [];
    private readonly TimeSpan _rest;
    private readonly TimeSpan _providerBudget;
    private readonly TimeSpan _chainBudget;
    private readonly Action<LlmCallDiagnostics>? _diagnostics;
    private readonly object _gate = new();
    private int _unhealthy;

    public FailoverLlmClient(
        IReadOnlyList<LlmProviderEntry> chain,
        int perProviderConcurrency = 2,
        TimeSpan? rest = null,
        Action<LlmCallDiagnostics>? diagnostics = null,
        TimeSpan? providerBudget = null,
        TimeSpan? chainBudget = null)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.Count == 0)
        {
            throw new ArgumentException("At least one provider is required.", nameof(chain));
        }

        _chain = chain;
        _gates = chain.ToDictionary(p => p.Name, _ => new SemaphoreSlim(perProviderConcurrency, perProviderConcurrency), StringComparer.Ordinal);
        _rest = rest ?? TimeSpan.FromSeconds(5);
        _providerBudget = providerBudget ?? DefaultProviderBudget;
        _chainBudget = chainBudget ?? DefaultChainBudget;
        _diagnostics = diagnostics;
    }

    public async Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        var tokens = RequestSize.Tokens(messages, tools);

        // A request that needs tools asks the providers suited to an agent first (a stable order, so the configured order decides among equals).
        IReadOnlyList<LlmProviderEntry> order = tools.Count > 0 ? [.. _chain.OrderBy(p => p.Capabilities is { AgentSuitable: false })] : _chain;
        void Report(LlmCallDiagnostics d) => ReportCore(d with { Tools = tools.Count, ApproxTokens = tokens });
        string? firstFailure = null;
        string? fallback = null;
        string? detail = null;
        for (var i = 0; i < order.Count; i++)
        {
            var provider = order[i];
            var last = i == order.Count - 1;
            if (IsResting(provider.Name) && !last)
            {
                firstFailure ??= "resting";
                continue;
            }

            if (Unsuitable(provider, tools.Count, tokens))
            {
                // Known not to support this request (no tool calling, context too small): skipped by capability, not by trial and error.
                firstFailure ??= "unsupported";
                continue;
            }

            var remaining = _chainBudget - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                firstFailure ??= "timeout";
                break;
            }

            // One budget covers waiting for the provider slot and the call itself; the caller cancellation always wins.
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(remaining < _providerBudget ? remaining : _providerBudget);
            var acquired = false;
            try
            {
                await _gates[provider.Name].WaitAsync(attempt.Token);
                acquired = true;
                var call = provider.Client.CompleteAsync(messages, tools, attempt.Token);
                LlmResponse response;
                try
                {
                    // A client that ignores cancellation is abandoned rather than awaited, so the chain moves on at the budget.
                    response = await call.WaitAsync(attempt.Token);
                }
                catch (OperationCanceledException)
                {
                    _ = call.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw;
                }

                Healthy(provider.Name);
                Report(new LlmCallDiagnostics(order[0].Name, firstFailure, fallback, provider.Name, clock.ElapsedMilliseconds, detail));
                return response;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // This provider used up its budget: it is slow, so it rests and the next one is asked at once.
                Rest(provider.Name);
                firstFailure ??= "timeout";
                detail ??= "provider budget exceeded";
                fallback = i + 1 < order.Count ? order[i + 1].Name : fallback;
            }
            catch (LlmException failure) when (failure.Kind is LlmFailureKind.Transient or LlmFailureKind.Protocol or LlmFailureKind.Rejected)
            {
                // Nothing was executed for this call, so another provider may try. A transient failure also lets the provider rest briefly;
                // a provider that merely refused this one request is not set aside (it is healthy for the next, different request).
                if (failure.Kind == LlmFailureKind.Transient)
                {
                    Rest(provider.Name, failure.RetryAfter);
                }

                firstFailure ??= ClassOf(failure);
                detail ??= failure.Detail;
                fallback = i + 1 < order.Count ? order[i + 1].Name : fallback;
            }
            catch (LlmException failure)
            {
                // A failure no other provider can fix (a bad key, a request JARVIS could not build): the chain stops, the cause is logged
                // by category, and the Brain answers with its own provider-neutral sentence.
                Report(new LlmCallDiagnostics(order[0].Name, ClassOf(failure), null, null, clock.ElapsedMilliseconds, $"{provider.Name}: {failure.Detail}"));
                throw;
            }
            finally
            {
                if (acquired)
                {
                    _gates[provider.Name].Release();
                }
            }
        }

        Report(new LlmCallDiagnostics(order[0].Name, firstFailure ?? "unavailable", fallback, null, clock.ElapsedMilliseconds, detail));
        throw new LlmException(AllUnavailableMessage, LlmFailureKind.Transient) { Category = LlmFailureCategory.ProviderUnavailable };
    }

    /// <summary>The sanitized class name for diagnostics: the structured category when the adapter set one, else the failure kind.</summary>
    public static string ClassOf(LlmException failure) =>
        failure.Category != LlmFailureCategory.Unknown ? failure.Category.ToString() : failure.Kind.ToString().ToLowerInvariant();

    private bool IsResting(string provider)
    {
        lock (_gate)
        {
            return _health.TryGetValue(provider, out var state) && Environment.TickCount64 < state.Until;
        }
    }

    // Cooldown doubles with each consecutive failure up to MaxRest and resets on the first success. Bounded: one entry per provider.
    private static bool Unsuitable(LlmProviderEntry provider, int toolCount, int approxTokens) =>
        provider.Capabilities is { } c && (toolCount > 0 && !c.SupportsTools || approxTokens > c.ApproxContextTokens * 8 / 10);

    private void Rest(string provider, TimeSpan? announced = null)
    {
        if (_rest <= TimeSpan.Zero)
        {
            return;
        }

        lock (_gate)
        {
            var failures = _health.TryGetValue(provider, out var state) ? Math.Min(state.Failures + 1, 8) : 1;
            var wait = TimeSpan.FromTicks(Math.Min(_rest.Ticks * (1L << (failures - 1)), MaxRest.Ticks));

            // A reset the provider announced (Retry-After) is honoured, within the same ceiling: set aside, never disabled.
            if (announced is { } reset && reset > wait)
            {
                wait = reset < MaxRest ? reset : MaxRest;
            }

            _health[provider] = (Environment.TickCount64 + (long)wait.TotalMilliseconds, failures);
        }
    }

    private void Healthy(string provider)
    {
        lock (_gate)
        {
            _health.Remove(provider);
        }
    }

    private void ReportCore(LlmCallDiagnostics diagnostics)
    {
        // A failure (or an answer from a fallback) marks the chain unhealthy; the next clean answer from the first provider is reported
        // once as a recovery, so a status shown from these lines never stays "degraded" or "unavailable" after the provider is back.
        var failing = diagnostics.FailureClass is not null || diagnostics.Final != diagnostics.Requested;
        var recovered = !failing && Interlocked.Exchange(ref _unhealthy, 0) == 1;
        if (failing)
        {
            Interlocked.Exchange(ref _unhealthy, 1);
        }

        // Only the chain's own names, a failure class and a time: never keys, URLs or conversation text.
        if (failing || recovered)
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
