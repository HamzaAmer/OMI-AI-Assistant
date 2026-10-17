using System.Net;
using Jarvis.Brain;
using Jarvis.Infrastructure.Llm;

namespace Jarvis.Infrastructure.Tests;

internal sealed class FakeProvider(Func<int, IReadOnlyList<ChatMessage>, Task<LlmResponse>> behavior) : ILlmClient
{
    private int _calls;
    private int _inFlight;
    private int _max;
    public readonly List<IReadOnlyList<ChatMessage>> Inputs = [];

    public int Calls => Volatile.Read(ref _calls);

    public int MaxInFlight => Volatile.Read(ref _max);

    public async Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        if (SelectorStub.IsSelector(messages))
        {
            return SelectorStub.Answer;
        }

        var call = Interlocked.Increment(ref _calls);
        lock (Inputs) { Inputs.Add(messages); }
        var now = Interlocked.Increment(ref _inFlight);
        int seen;
        while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen)
        {
        }

        try
        {
            return await behavior(call, messages);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    public static FakeProvider Says(string text, int delayMs = 0) => new(async (_, _) =>
    {
        if (delayMs > 0) { await Task.Delay(delayMs); }
        return new LlmResponse(text, [], "t/model");
    });

    public static FakeProvider Fails(LlmFailureKind kind, string message = "provider says no") => new((_, _) => throw new LlmException(message, kind));
}

public class FailoverTests
{
    private static readonly IReadOnlyList<ChatMessage> Hello = [new(ChatRole.User, "hi")];

    private static FailoverLlmClient Chain(FakeProvider groq, FakeProvider gemini, FakeProvider? openRouter = null, TimeSpan? rest = null, List<LlmCallDiagnostics>? log = null)
    {
        var entries = new List<LlmProviderEntry> { new("groq", groq), new("gemini", gemini) };
        if (openRouter is not null)
        {
            entries.Add(new LlmProviderEntry("openrouter", openRouter));
        }

        return new FailoverLlmClient(entries, rest: rest ?? TimeSpan.Zero, diagnostics: d => { if (log is not null) { lock (log) { log.Add(d); } } });
    }

    [Fact]
    public async Task A_rate_limited_primary_fails_over_to_the_second_provider_without_telling_the_user()
    {
        var log = new List<LlmCallDiagnostics>();
        var groq = FakeProvider.Fails(LlmFailureKind.Transient, "Groq is rate limiting requests");
        var gemini = FakeProvider.Says("from gemini");
        var client = Chain(groq, gemini, log: log);

        var response = await client.CompleteAsync(Hello, []);
        Assert.Equal("from gemini", response.Content);
        Assert.Equal(1, groq.Calls);
        var d = Assert.Single(log);
        Assert.Equal(("groq", "transient", "gemini", "gemini"), (d.Requested, d.FailureClass, d.Fallback, d.Final));
    }

    [Fact]
    public async Task A_second_transient_failure_falls_through_to_the_third_provider()
    {
        var client = Chain(FakeProvider.Fails(LlmFailureKind.Transient), FakeProvider.Fails(LlmFailureKind.Transient), FakeProvider.Says("from openrouter"));
        Assert.Equal("from openrouter", (await client.CompleteAsync(Hello, [])).Content);
    }

    [Fact]
    public async Task When_every_provider_fails_transiently_there_is_one_clean_message()
    {
        var log = new List<LlmCallDiagnostics>();
        var groq = FakeProvider.Fails(LlmFailureKind.Transient, "Groq is rate limiting requests or the quota is used up.");
        var gemini = FakeProvider.Fails(LlmFailureKind.Transient);
        var openRouter = FakeProvider.Fails(LlmFailureKind.Transient);
        var client = Chain(groq, gemini, openRouter, log: log);

        var failure = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Hello, []));
        Assert.Equal(FailoverLlmClient.AllUnavailableMessage, failure.Message);
        Assert.DoesNotContain("Groq", failure.Message);
        Assert.Equal([1, 1, 1], new[] { groq.Calls, gemini.Calls, openRouter.Calls });
        Assert.Null(Assert.Single(log).Final);
    }

    [Theory]
    [InlineData(LlmFailureKind.Permanent)]
    [InlineData(LlmFailureKind.Unknown)]
    public async Task A_configuration_failure_is_surfaced_and_never_silently_retried_elsewhere(LlmFailureKind kind)
    {
        var groq = FakeProvider.Fails(kind, "Groq rejected the API key (invalid or without access). Check GROQ_API_KEY.");
        var gemini = FakeProvider.Says("should not be asked");
        var client = Chain(groq, gemini);

        var failure = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Hello, []));
        Assert.Contains("GROQ_API_KEY", failure.Message);
        Assert.Equal(0, gemini.Calls);
    }

    [Fact]
    public async Task An_unusable_answer_may_be_asked_of_the_next_provider()
    {
        var client = Chain(FakeProvider.Fails(LlmFailureKind.Protocol, "The model produced a malformed tool call."), FakeProvider.Says("clean answer"));
        Assert.Equal("clean answer", (await client.CompleteAsync(Hello, [])).Content);
    }

    [Fact]
    public async Task The_next_call_starts_from_the_primary_again_so_a_recovered_provider_is_used()
    {
        var groq = new FakeProvider((call, _) => call == 1
            ? throw new LlmException("rate limited", LlmFailureKind.Transient)
            : Task.FromResult(new LlmResponse("from groq", [], "t/model")));
        var gemini = FakeProvider.Says("from gemini");
        var client = Chain(groq, gemini, rest: TimeSpan.Zero);

        Assert.Equal("from gemini", (await client.CompleteAsync(Hello, [])).Content);
        Assert.Equal("from groq", (await client.CompleteAsync(Hello, [])).Content);
    }

    [Fact]
    public async Task A_throttled_provider_rests_briefly_so_later_calls_skip_it_and_then_it_is_used_again()
    {
        var groq = FakeProvider.Fails(LlmFailureKind.Transient);
        var gemini = FakeProvider.Says("from gemini");
        var client = Chain(groq, gemini, rest: TimeSpan.FromMilliseconds(300));

        await client.CompleteAsync(Hello, []);
        await client.CompleteAsync(Hello, []);
        await client.CompleteAsync(Hello, []);
        Assert.Equal(1, groq.Calls);

        await Task.Delay(400);
        await client.CompleteAsync(Hello, []);
        Assert.Equal(2, groq.Calls);
    }

    [Fact]
    public async Task A_heavily_throttled_primary_causes_no_fallback_storm_and_no_deadlock()
    {
        var groq = FakeProvider.Fails(LlmFailureKind.Transient);
        var gemini = FakeProvider.Says("from gemini", delayMs: 20);
        var client = new FailoverLlmClient(
            [new LlmProviderEntry("groq", groq), new LlmProviderEntry("gemini", gemini)], perProviderConcurrency: 2, rest: TimeSpan.FromSeconds(30));

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => client.CompleteAsync(Hello, []))).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.All(results, r => Assert.Equal("from gemini", r.Content));
        Assert.InRange(groq.Calls, 1, 3);
        Assert.InRange(gemini.MaxInFlight, 1, 2);
        Assert.Equal(30, gemini.Calls);
    }

    [Fact]
    public async Task Failover_is_per_command_one_command_may_use_the_backup_while_another_stays_on_the_primary()
    {
        var groq = new FakeProvider((call, messages) => messages.Any(m => m.Content == "command A")
            ? throw new LlmException("rate limited", LlmFailureKind.Transient)
            : Task.FromResult(new LlmResponse("groq answer to " + messages.Last(m => m.Role == ChatRole.User).Content, [], "t/model")));
        var gemini = FakeProvider.Says("gemini answer");
        var client = Chain(groq, gemini, rest: TimeSpan.Zero);
        var rig = new DesktopRig();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var a = new BrainService(client, h.Registry, new AutoGate(false));
        var b = new BrainService(client, h.Registry, new AutoGate(false));

        var resultA = await a.RespondAsync("command A");
        var resultB = await b.RespondAsync("command B");

        Assert.Equal("gemini answer", resultA.Text);
        Assert.Equal("groq answer to command B", resultB.Text);
        Assert.DoesNotContain(groq.Inputs.Last(), m => m.Content == "command A");
        Assert.DoesNotContain(gemini.Inputs.Single(), m => m.Content == "command B");
    }

    [Fact]
    public async Task A_provider_failing_before_a_tool_call_lets_the_next_provider_continue_and_the_action_runs_once()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify Premium", "Spotify");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var groq = new FakeProvider((call, _) => call == 1
            ? throw new LlmException("rate limited", LlmFailureKind.Transient)
            : Task.FromResult(new LlmResponse("all done", [], "t/model")));
        var gemini = new FakeProvider((_, _) => Task.FromResult(new LlmResponse(null, [new ToolCall("c1", "maximize_window", "{\"target\":\"Spotify\"}")], "t/model")));
        var brain = new BrainService(Chain(groq, gemini, rest: TimeSpan.Zero), h.Registry, new AutoGate(false));

        var reply = await brain.RespondAsync("كبر Spotify");

        Assert.Equal("all done", reply.Text);
        Assert.Single(rig.Windows.Log, l => l == $"maximize {window.Handle}");
    }

    [Fact]
    public async Task A_provider_failure_after_an_action_ran_never_runs_the_action_again()
    {
        var rig = new DesktopRig();
        rig.Add("Spotify Premium", "Spotify");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var groq = new FakeProvider((call, _) => call == 1
            ? Task.FromResult(new LlmResponse(null, [new ToolCall("c1", "maximize_window", "{\"target\":\"Spotify\"}")], "t/model"))
            : throw new LlmException("rate limited", LlmFailureKind.Transient));
        var gemini = FakeProvider.Fails(LlmFailureKind.Transient);
        var openRouter = FakeProvider.Fails(LlmFailureKind.Transient);
        var brain = new BrainService(Chain(groq, gemini, openRouter, rest: TimeSpan.Zero), h.Registry, new AutoGate(false));

        var reply = await brain.RespondAsync("كبر Spotify");

        Assert.True(reply.Failed);
        Assert.Equal(BrainService.ModelUnavailableArabic, reply.Text);
        Assert.Single(rig.Windows.Log, l => l.StartsWith("maximize"));
        Assert.Single(h.Scalars("SELECT attempt_id FROM executions"));
    }

    [Fact]
    public async Task A_pending_approval_is_unaffected_by_provider_failover_in_another_command()
    {
        var rig = new DesktopRig();
        var spotify = rig.Add("Spotify Premium", "Spotify");
        rig.Add("Untitled - Notepad", "notepad");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var close = new LlmResponse(null, [new ToolCall("c1", "close_application", "{\"target\":\"Spotify\"}")], "t/model");
        var groq = new FakeProvider((_, messages) => messages.Any(m => m.Content == "close it")
            ? Task.FromResult(messages.Any(m => m.Role == ChatRole.Tool) ? new LlmResponse("closed", [], "t/model") : close)
            : throw new LlmException("rate limited", LlmFailureKind.Transient));
        var gemini = FakeProvider.Says("status ok");
        var client = Chain(groq, gemini, rest: TimeSpan.Zero);
        var gate = new ManualGateForFailover();

        var pending = new BrainService(client, h.Registry, gate).RespondAsync("close it");
        await gate.AskedAsync();
        var other = await new BrainService(client, h.Registry, new AutoGate(false)).RespondAsync("how is it going");
        Assert.Equal("status ok", other.Text);
        Assert.False(pending.IsCompleted);
        Assert.True(rig.Windows.Exists(spotify.Handle));

        gate.Approve();
        await pending;
        Assert.False(rig.Windows.Exists(spotify.Handle));
    }

    private sealed class ManualGateForFailover : IApprovalGate
    {
        private readonly TaskCompletionSource _asked = new();
        private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task AskedAsync() => _asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Approve() => _decision.SetResult(true);

        public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            _asked.TrySetResult();
            return new ApprovalDecision(request.CallId, request.Fingerprint, await _decision.Task, "id");
        }
    }

    private sealed class Handler(HttpStatusCode status, string body = "{}") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    [Theory]
    [InlineData("groq", 429, LlmFailureKind.Transient)]
    [InlineData("groq", 503, LlmFailureKind.Transient)]
    [InlineData("groq", 401, LlmFailureKind.Permanent)]
    [InlineData("groq", 400, LlmFailureKind.Rejected)]
    [InlineData("gemini", 429, LlmFailureKind.Transient)]
    [InlineData("gemini", 500, LlmFailureKind.Transient)]
    [InlineData("gemini", 403, LlmFailureKind.Permanent)]
    [InlineData("openrouter", 429, LlmFailureKind.Transient)]
    [InlineData("openrouter", 502, LlmFailureKind.Transient)]
    [InlineData("openrouter", 401, LlmFailureKind.Permanent)]
    public async Task Each_provider_client_classifies_its_http_failures(string provider, int status, LlmFailureKind expected)
    {
        string? Env(string n) => n switch
        {
            "JARVIS_LLM_PROVIDER" => provider,
            "GROQ_API_KEY" or "GEMINI_API_KEY" or "OPENROUTER_API_KEY" => "key",
            _ => null,
        };
        Assert.True(LlmSettings.TryLoadSelected(Env, out var settings, out _));
        using var http = new HttpClient(new Handler((HttpStatusCode)status));
        var client = LlmClientFactory.Create(http, settings);

        var failure = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync([new ChatMessage(ChatRole.User, "hi")], []));
        Assert.Equal(expected, failure.Kind);
    }

    private static string? Env(Dictionary<string, string> values, string name) => values.GetValueOrDefault(name);

    [Fact]
    public void The_default_chain_is_groq_gemini_openrouter_using_whichever_keys_exist()
    {
        var all = new Dictionary<string, string> { ["GROQ_API_KEY"] = "g", ["GEMINI_API_KEY"] = "m", ["OPENROUTER_API_KEY"] = "o" };
        Assert.True(LlmSettings.TryLoadChain(n => Env(all, n), out var chain, out _));
        Assert.Equal([LlmProvider.Groq, LlmProvider.Gemini, LlmProvider.OpenRouter], chain.Select(c => c.Provider));

        var some = new Dictionary<string, string> { ["GROQ_API_KEY"] = "g", ["OPENROUTER_API_KEY"] = "o" };
        Assert.True(LlmSettings.TryLoadChain(n => Env(some, n), out var partial, out _));
        Assert.Equal([LlmProvider.Groq, LlmProvider.OpenRouter], partial.Select(c => c.Provider));

        var groqOnly = new Dictionary<string, string> { ["GROQ_API_KEY"] = "g" };
        Assert.True(LlmSettings.TryLoadChain(n => Env(groqOnly, n), out var one, out _));
        Assert.Single(one);
    }

    [Fact]
    public void An_explicit_single_provider_means_exactly_that_provider_with_no_fallback()
    {
        var env = new Dictionary<string, string> { ["JARVIS_LLM_PROVIDER"] = "gemini", ["GROQ_API_KEY"] = "g", ["GEMINI_API_KEY"] = "m", ["OPENROUTER_API_KEY"] = "o" };
        Assert.True(LlmSettings.TryLoadChain(n => Env(env, n), out var chain, out _));
        Assert.Equal([LlmProvider.Gemini], chain.Select(c => c.Provider));

        env.Remove("GEMINI_API_KEY");
        Assert.False(LlmSettings.TryLoadChain(n => Env(env, n), out _, out var error));
        Assert.Contains("GEMINI_API_KEY", error);
    }

    [Fact]
    public void An_explicit_chain_is_ordered_validated_and_never_prints_keys()
    {
        var env = new Dictionary<string, string> { ["JARVIS_LLM_PROVIDER_CHAIN"] = "openrouter, groq", ["GROQ_API_KEY"] = "SECRET-G", ["OPENROUTER_API_KEY"] = "SECRET-O" };
        Assert.True(LlmSettings.TryLoadChain(n => Env(env, n), out var chain, out _));
        Assert.Equal([LlmProvider.OpenRouter, LlmProvider.Groq], chain.Select(c => c.Provider));
        Assert.All(chain, c => Assert.DoesNotContain("SECRET", c.ToString()));

        env["JARVIS_LLM_PROVIDER_CHAIN"] = "groq,gemini";
        Assert.False(LlmSettings.TryLoadChain(n => Env(env, n), out _, out var missing));
        Assert.Contains("GEMINI_API_KEY", missing);

        env["JARVIS_LLM_PROVIDER_CHAIN"] = "groq,banana";
        Assert.False(LlmSettings.TryLoadChain(n => Env(env, n), out _, out var unknown));
        Assert.Contains("groq, cerebras, cloudflare, gemini, openrouter", unknown);
    }

    [Fact]
    public void With_no_key_at_all_the_error_names_the_default_variable()
    {
        Assert.False(LlmSettings.TryLoadChain(_ => null, out _, out var error));
        Assert.Contains("GROQ_API_KEY", error);
    }
}
