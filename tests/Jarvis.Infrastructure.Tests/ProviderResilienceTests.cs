using System.Net;
using Jarvis.Brain;
using Jarvis.Infrastructure.Llm;

namespace Jarvis.Infrastructure.Tests;

/// <summary>
/// The provider chain's fallback matrix and the owner-facing failure text. Every provider is a fake or a fake HTTP handler: no
/// network, no key, no real model. Decisions are made from structured categories, never from message wording.
/// </summary>
public class ProviderResilienceTests
{
    private const string RawGroq = "Groq rejected the request.";
    private static readonly IReadOnlyList<ChatMessage> Hello = [new(ChatRole.User, "hi")];

    private static FakeProvider Throws(LlmFailureKind kind, LlmFailureCategory category, string message = RawGroq) =>
        new((_, _) => throw new LlmException(message, kind) { Category = category, Detail = "400: some provider detail" });

    private static FailoverLlmClient Chain(ILlmClient groq, ILlmClient gemini, ILlmClient? openRouter = null, List<LlmCallDiagnostics>? log = null)
    {
        var entries = new List<LlmProviderEntry> { new("groq", groq), new("gemini", gemini) };
        if (openRouter is not null)
        {
            entries.Add(new LlmProviderEntry("openrouter", openRouter));
        }

        return new FailoverLlmClient(entries, rest: TimeSpan.Zero, diagnostics: d => { if (log is not null) { lock (log) { log.Add(d); } } });
    }

    private static BrainService Brain(ILlmClient llm) => new(llm, new ToolRegistry([]), new AutoGate(false));

    [Fact]
    public async Task A_groq_success_asks_nobody_else()
    {
        var gemini = FakeProvider.Says("from gemini");
        var response = await Chain(FakeProvider.Says("from groq"), gemini).CompleteAsync(Hello, []);

        Assert.Equal("from groq", response.Content);
        Assert.Equal(0, gemini.Calls);
    }

    [Theory]
    [InlineData(LlmFailureKind.Transient, LlmFailureCategory.ProviderUnavailable)]
    [InlineData(LlmFailureKind.Transient, LlmFailureCategory.RateLimited)]
    [InlineData(LlmFailureKind.Transient, LlmFailureCategory.Timeout)]
    [InlineData(LlmFailureKind.Transient, LlmFailureCategory.NetworkUnavailable)]
    [InlineData(LlmFailureKind.Rejected, LlmFailureCategory.RequestRejected)]
    [InlineData(LlmFailureKind.Rejected, LlmFailureCategory.ModelUnavailable)]
    [InlineData(LlmFailureKind.Protocol, LlmFailureCategory.MalformedResponse)]
    public async Task B_to_D_a_failure_another_provider_can_fix_continues_to_gemini(LlmFailureKind kind, LlmFailureCategory category)
    {
        var log = new List<LlmCallDiagnostics>();
        var response = await Chain(Throws(kind, category), FakeProvider.Says("from gemini"), log: log).CompleteAsync(Hello, []);

        Assert.Equal("from gemini", response.Content);
        var diagnostics = Assert.Single(log);
        Assert.Equal(category.ToString(), diagnostics.FailureClass);
        Assert.Equal(("groq", "gemini", "gemini"), (diagnostics.Requested, diagnostics.Fallback, diagnostics.Final));
    }

    [Fact]
    public async Task E_and_F_the_chain_reaches_openrouter_when_the_first_two_fail_either_way()
    {
        var unavailable = await Chain(
            Throws(LlmFailureKind.Transient, LlmFailureCategory.ProviderUnavailable), Throws(LlmFailureKind.Transient, LlmFailureCategory.RateLimited),
            FakeProvider.Says("from openrouter")).CompleteAsync(Hello, []);
        var rejected = await Chain(
            Throws(LlmFailureKind.Rejected, LlmFailureCategory.RequestRejected), Throws(LlmFailureKind.Rejected, LlmFailureCategory.ModelUnavailable),
            FakeProvider.Says("from openrouter")).CompleteAsync(Hello, []);

        Assert.Equal("from openrouter", unavailable.Content);
        Assert.Equal("from openrouter", rejected.Content);
    }

    [Fact]
    public async Task G_when_every_provider_fails_the_owner_gets_one_generic_sentence_in_their_language()
    {
        var chain = Chain(
            Throws(LlmFailureKind.Rejected, LlmFailureCategory.RequestRejected, RawGroq),
            Throws(LlmFailureKind.Transient, LlmFailureCategory.RateLimited, "Gemini error 429 {\"error\":{\"status\":\"RESOURCE_EXHAUSTED\"}}"),
            Throws(LlmFailureKind.Transient, LlmFailureCategory.ProviderUnavailable, "OpenRouter had a service error."));
        var brain = Brain(chain);

        var arabic = await brain.RespondAsync("اشرح لي الفرق بين RAM و ROM");
        var english = await brain.RespondAsync("explain the difference between RAM and ROM");

        Assert.True(arabic.Failed);
        Assert.Equal("خدمة الذكاء الاصطناعي غير متاحة حالياً. جرب مرة ثانية بعد شوية.", arabic.Text);
        Assert.Equal(BrainService.ModelUnavailableEnglish, english.Text);
        foreach (var text in new[] { arabic.Text, english.Text })
        {
            Assert.DoesNotContain("Groq", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Gemini", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("429", text);
            Assert.DoesNotContain("OpenRouter", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task H_an_authentication_failure_is_classified_stops_the_chain_and_never_leaks_the_key_variable()
    {
        var log = new List<LlmCallDiagnostics>();
        var gemini = FakeProvider.Says("from gemini");
        var groq = Throws(LlmFailureKind.Permanent, LlmFailureCategory.AuthenticationFailed, "Groq rejected the API key (invalid or without access). Check GROQ_API_KEY.");
        var brain = Brain(Chain(groq, gemini, log: log));

        var reply = await brain.RespondAsync("what is a CPU?");

        Assert.True(reply.Failed);
        Assert.Equal(BrainService.ModelUnavailableEnglish, reply.Text);
        Assert.DoesNotContain("GROQ_API_KEY", reply.Text);
        Assert.Equal(0, gemini.Calls);
        Assert.Equal("AuthenticationFailed", Assert.Single(log).FailureClass);
    }

    [Fact]
    public async Task I_cancellation_is_not_a_provider_failure_and_asks_no_other_provider()
    {
        using var cancel = new CancellationTokenSource();
        var gemini = FakeProvider.Says("from gemini");
        var waiting = new Waiting();
        var chain = Chain(waiting, gemini);

        var call = chain.CompleteAsync(Hello, [], cancel.Token);
        await waiting.Started.Task;
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(0, gemini.Calls);
    }

    [Fact]
    public async Task J_a_request_jarvis_cannot_build_is_not_replayed_to_every_provider()
    {
        var gemini = FakeProvider.Says("from gemini");
        var openRouter = FakeProvider.Says("from openrouter");
        var groq = Throws(LlmFailureKind.Permanent, LlmFailureCategory.InvalidAdapterRequest, "JARVIS could not build the model request.");

        await Assert.ThrowsAsync<LlmException>(() => Chain(groq, gemini, openRouter).CompleteAsync(Hello, []));

        Assert.Equal(0, gemini.Calls);
        Assert.Equal(0, openRouter.Calls);
        Assert.Equal(1, groq.Calls);
    }

    // ------------------------------------------------------------------ the real adapters classify from status, not wording

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private static ILlmClient Client(string provider, HttpStatusCode status, string body = "{\"error\":{\"message\":\"x\"}}")
    {
        string? Env(string n) => n switch
        {
            "JARVIS_LLM_PROVIDER" => provider,
            "GROQ_API_KEY" or "GEMINI_API_KEY" or "OPENROUTER_API_KEY" => "test-key-not-real",
            _ => null,
        };
        Assert.True(LlmSettings.TryLoadSelected(Env, out var settings, out _));
        return LlmClientFactory.Create(new HttpClient(new Handler(status, body)), settings);
    }

    [Theory]
    [InlineData("groq", 400, LlmFailureKind.Rejected, LlmFailureCategory.RequestRejected)]
    [InlineData("groq", 422, LlmFailureKind.Rejected, LlmFailureCategory.RequestRejected)]
    [InlineData("groq", 404, LlmFailureKind.Rejected, LlmFailureCategory.ModelUnavailable)]
    [InlineData("groq", 401, LlmFailureKind.Permanent, LlmFailureCategory.AuthenticationFailed)]
    [InlineData("groq", 429, LlmFailureKind.Transient, LlmFailureCategory.RateLimited)]
    [InlineData("groq", 500, LlmFailureKind.Transient, LlmFailureCategory.ProviderUnavailable)]
    [InlineData("gemini", 400, LlmFailureKind.Rejected, LlmFailureCategory.RequestRejected)]
    [InlineData("gemini", 404, LlmFailureKind.Rejected, LlmFailureCategory.ModelUnavailable)]
    [InlineData("gemini", 403, LlmFailureKind.Permanent, LlmFailureCategory.AuthenticationFailed)]
    [InlineData("gemini", 429, LlmFailureKind.Transient, LlmFailureCategory.RateLimited)]
    [InlineData("openrouter", 400, LlmFailureKind.Rejected, LlmFailureCategory.RequestRejected)]
    [InlineData("openrouter", 402, LlmFailureKind.Permanent, LlmFailureCategory.AuthenticationFailed)]
    [InlineData("openrouter", 503, LlmFailureKind.Transient, LlmFailureCategory.ProviderUnavailable)]
    public async Task Adapters_set_a_kind_and_category_from_the_http_status(string provider, int status, LlmFailureKind kind, LlmFailureCategory category)
    {
        var failure = await Assert.ThrowsAsync<LlmException>(() => Client(provider, (HttpStatusCode)status).CompleteAsync(Hello, []));

        Assert.Equal((kind, category), (failure.Kind, failure.Category));
    }

    [Fact]
    public async Task A_real_groq_400_falls_back_and_the_owner_only_sees_the_answer()
    {
        var chain = Chain(Client("groq", HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"model decommissioned\"}}"), FakeProvider.Says("from gemini"));

        var reply = await Brain(chain).RespondAsync("what is a CPU?");

        Assert.False(reply.Failed);
        Assert.Equal("from gemini", reply.Text);
    }

    [Fact]
    public async Task A_lone_provider_that_rejects_the_request_still_shows_only_the_neutral_sentence_and_logs_a_category()
    {
        var lines = new List<string>();
        string? Env(string n) => n switch { "JARVIS_LLM_PROVIDER" => "groq", "GROQ_API_KEY" => "test-key-not-real", _ => null };
        Assert.True(LlmSettings.TryLoadSelected(Env, out var settings, out _));
        var http = new HttpClient(new Handler(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"nope test-key-not-real\"}}"));
        var chain = LlmClientFactory.CreateChain([settings], s => LlmClientFactory.Create(http, s), lines.Add);

        var reply = await Brain(chain).RespondAsync("اشرح لي الفرق بين RAM و ROM");

        Assert.Equal(BrainService.ModelUnavailableArabic, reply.Text);
        var line = Assert.Single(lines);
        Assert.Contains("RequestRejected", line);
        Assert.DoesNotContain("test-key-not-real", line);
    }

    [Fact]
    public async Task The_chain_reports_a_recovery_once_after_a_failure_so_a_status_built_from_the_lines_does_not_stay_stuck()
    {
        var log = new List<LlmCallDiagnostics>();
        var calls = 0;
        var groq = new FakeProvider((n, _) => ++calls == 1
            ? throw new LlmException(RawGroq, LlmFailureKind.Transient) { Category = LlmFailureCategory.RateLimited }
            : Task.FromResult(new LlmResponse("from groq", [], "t/model")));
        var chain = Chain(groq, FakeProvider.Says("from gemini"), log: log);

        await chain.CompleteAsync(Hello, []);
        await chain.CompleteAsync(Hello, []);
        await chain.CompleteAsync(Hello, []);

        Assert.Equal(2, log.Count);
        Assert.Equal(("RateLimited", "gemini"), (log[0].FailureClass, log[0].Final));
        Assert.Equal((null, "groq"), (log[1].FailureClass, log[1].Final));
    }

    [Fact]
    public async Task A_lone_provider_that_failed_and_then_answers_reports_the_recovery()
    {
        var lines = new List<string>();
        var attempt = 0;
        var settings = LlmSettings.TryLoadSelected(n => n switch { "JARVIS_LLM_PROVIDER" => "groq", "GROQ_API_KEY" => "test-key-not-real", _ => null }, out var s, out _) ? s! : throw new InvalidOperationException();
        var http = new HttpClient(new FlipHandler(() => ++attempt == 1));
        var chain = LlmClientFactory.CreateChain([settings], x => LlmClientFactory.Create(http, x), lines.Add);

        await Assert.ThrowsAsync<LlmException>(() => chain.CompleteAsync(Hello, []));
        await chain.CompleteAsync(Hello, []);

        Assert.Equal(2, lines.Count);
        Assert.Contains("RateLimited", lines[0]);
        Assert.True(lines[0].Contains("[429]"), lines[0]);
        Assert.DoesNotContain("SECRET PROVIDER TEXT", lines[0]);
        Assert.Contains("ok;", lines[1]);
    }

    private sealed class FlipHandler(Func<bool> fail) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fail()
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"error\":{\"message\":\"SECRET PROVIDER TEXT\"}}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"model\":\"m\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"OK\"}}]}") });
    }

    private sealed class Waiting : ILlmClient
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LlmResponse> CompleteAsync(
            IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new LlmResponse("never", [], null);
        }
    }
}
