using System.Net;
using Jarvis.Brain;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

/// <summary>The free-provider foundation: configuration, capabilities, cost safety, capability-aware failover, and capacity simulations.</summary>
public class ProviderExpansionTests
{
    private const string Account = "0123456789abcdef0123456789abcdef";

    private static Func<string, string?> Env(params (string Key, string Value)[] pairs)
    {
        var map = pairs.ToDictionary(p => p.Key, p => p.Value);
        return key => map.GetValueOrDefault(key);
    }

    private static readonly IReadOnlyList<ChatMessage> Hello = [new(ChatRole.User, "hi")];

    private static LlmProviderEntry Entry(string name, ILlmClient client, bool tools = true, int context = 100_000, bool agent = true) =>
        new(name, client, new LlmProviderCapabilities(name, "m", tools, true, true, context, true, !tools, agent));

    private static LlmToolDefinition Tool(string name) => new(name, "d", "{}");

    // ---- registry ----

    [Fact]
    public void Providers_without_credentials_are_skipped_and_the_order_is_deterministic()
    {
        Assert.True(LlmSettings.TryLoadChain(Env(("GROQ_API_KEY", "g"), ("OPENROUTER_API_KEY", "o"), ("CEREBRAS_API_KEY", "c")), out var chain, out _));

        Assert.Equal([LlmProvider.Groq, LlmProvider.Cerebras, LlmProvider.OpenRouter], chain.Select(c => c.Provider));
    }

    [Fact]
    public void A_full_chain_orders_groq_cerebras_cloudflare_gemini_openrouter()
    {
        var env = Env(("GROQ_API_KEY", "g"), ("GEMINI_API_KEY", "m"), ("OPENROUTER_API_KEY", "o"), ("CEREBRAS_API_KEY", "c"),
            ("CLOUDFLARE_ACCOUNT_ID", Account), ("CLOUDFLARE_API_TOKEN", "t"));

        Assert.True(LlmSettings.TryLoadChain(env, out var chain, out _));

        Assert.Equal(["Groq", "Cerebras", "Cloudflare", "Gemini", "OpenRouter"], chain.Select(c => c.Provider.ToString()));
    }

    [Fact]
    public void Cloudflare_needs_both_the_account_and_the_token_and_a_plain_account_id()
    {
        Assert.False(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "cloudflare"), ("CLOUDFLARE_API_TOKEN", "t")), out _, out var missing));
        Assert.Contains("CLOUDFLARE_ACCOUNT_ID", missing);
        Assert.False(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "cloudflare"), ("CLOUDFLARE_ACCOUNT_ID", "../evil"), ("CLOUDFLARE_API_TOKEN", "t")), out _, out _));

        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "cloudflare"), ("CLOUDFLARE_ACCOUNT_ID", Account), ("CLOUDFLARE_API_TOKEN", "SECRET-T")), out var settings, out _));
        Assert.Equal($"https://api.cloudflare.com/client/v4/accounts/{Account}/ai/v1", settings.BaseUrl);
        Assert.Equal(LlmSettings.DefaultCloudflareModel, settings.Model);
        Assert.DoesNotContain("SECRET-T", settings.ToString());
    }

    [Fact]
    public void Another_cloudflare_model_can_be_chosen_explicitly()
    {
        Assert.True(LlmSettings.TryLoadSelected(
            Env(("JARVIS_LLM_PROVIDER", "cloudflare"), ("CLOUDFLARE_ACCOUNT_ID", Account), ("CLOUDFLARE_API_TOKEN", "t"), ("JARVIS_CLOUDFLARE_MODEL", "@cf/some/model")),
            out var settings, out _));
        Assert.Equal("@cf/some/model", settings.Model);
    }

    [Theory]
    [InlineData("<0123456789abcdef0123456789abcdef>", "<TOKEN-VALUE_1>")]
    [InlineData("\"0123456789abcdef0123456789abcdef\"", "'TOKEN-VALUE_1'")]
    [InlineData("  0123456789abcdef0123456789abcdef ", " TOKEN-VALUE_1 ")]
    public void Credentials_pasted_with_placeholder_brackets_or_quotes_still_work_and_are_never_shown(string account, string token)
    {
        Assert.True(LlmSettings.TryLoadSelected(
            Env(("JARVIS_LLM_PROVIDER", "cloudflare"), ("CLOUDFLARE_ACCOUNT_ID", account), ("CLOUDFLARE_API_TOKEN", token)), out var settings, out _));

        Assert.Equal("https://api.cloudflare.com/client/v4/accounts/0123456789abcdef0123456789abcdef/ai/v1", settings.BaseUrl);
        Assert.Equal("TOKEN-VALUE_1", settings.ApiKey);
        Assert.DoesNotContain("TOKEN-VALUE", settings.ToString());
    }

    // ---- free safety ----

    [Theory]
    [InlineData("openrouter/free", true)]
    [InlineData("nvidia/nemotron-3.5-lightning:free", true)]
    [InlineData("anthropic/claude-opus-4", false)]
    [InlineData("openai/gpt-5", false)]
    public void OpenRouter_only_uses_a_free_model_unless_the_owner_opts_in(string model, bool free)
    {
        var ok = LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", model)), out var settings, out var error);

        Assert.Equal(free, ok);
        if (!free)
        {
            Assert.Contains("JARVIS_OPENROUTER_ALLOW_PAID", error);
            Assert.True(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", model), ("JARVIS_OPENROUTER_ALLOW_PAID", "1")), out settings, out _));
            Assert.Equal(model, settings.Model);
        }
    }

    [Fact]
    public void A_paid_openrouter_model_does_not_enter_the_default_chain_and_does_not_hide_the_other_providers()
    {
        Assert.True(LlmSettings.TryLoadChain(Env(("GROQ_API_KEY", "g"), ("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", "openai/gpt-5")), out var chain, out _));

        Assert.Equal([LlmProvider.Groq], chain.Select(c => c.Provider));
    }

    [Fact]
    public void The_default_models_are_the_verified_free_ones()
    {
        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "cerebras"), ("CEREBRAS_API_KEY", "c")), out var cerebras, out _));
        Assert.Equal("gpt-oss-120b", cerebras.Model);
        Assert.Equal("@cf/zai-org/glm-4.7-flash", LlmSettings.DefaultCloudflareModel);
        Assert.Equal("openrouter/free", LlmSettings.DefaultModel);
    }

    // ---- capabilities ----

    [Fact]
    public void Capabilities_describe_each_provider_in_technical_facts()
    {
        Assert.True(LlmSettings.TryLoadChain(
            Env(("GROQ_API_KEY", "g"), ("CEREBRAS_API_KEY", "c"), ("OPENROUTER_API_KEY", "o")), out var chain, out _));

        var all = chain.Select(LlmProviderCapabilities.For).ToDictionary(c => c.ProviderId);

        Assert.True(all["groq"].AgentSuitable);
        Assert.True(all["groq"].SupportsTools);
        Assert.Equal(8_192, all["cerebras"].ApproxContextTokens);
        Assert.False(all["openrouter"].AgentSuitable);
        Assert.All(all.Values, c => Assert.True(c.FreeTier));
    }

    // ---- failover by capability ----

    [Fact]
    public async Task A_request_with_tools_skips_a_provider_that_cannot_call_them()
    {
        var noTools = FakeProvider.Says("from knowledge-only");
        var withTools = FakeProvider.Says("from tool provider");
        var chain = new FailoverLlmClient([Entry("a", noTools, tools: false), Entry("b", withTools)]);

        var response = await chain.CompleteAsync(Hello, [Tool("fs_list")]);

        Assert.Equal("from tool provider", response.Content);
        Assert.Equal(0, noTools.Calls);
    }

    [Fact]
    public async Task A_request_too_large_for_a_providers_context_skips_it_and_a_small_one_does_not()
    {
        var small = FakeProvider.Says("from small");
        var large = FakeProvider.Says("from large");
        var chain = new FailoverLlmClient([Entry("small", small, context: 1000), Entry("large", large)]);
        var big = new List<ChatMessage> { new(ChatRole.User, new string('x', 9000)) };

        Assert.Equal("from large", (await chain.CompleteAsync(big, [])).Content);
        Assert.Equal(0, small.Calls);
        Assert.Equal("from small", (await chain.CompleteAsync(Hello, [])).Content);
    }

    [Fact]
    public async Task A_tool_request_asks_the_agent_suited_providers_first()
    {
        var general = FakeProvider.Says("from general");
        var agent = FakeProvider.Says("from agent");
        var chain = new FailoverLlmClient([Entry("general", general, agent: false), Entry("agent", agent)]);

        Assert.Equal("from agent", (await chain.CompleteAsync(Hello, [Tool("fs_list")])).Content);
        Assert.Equal("from general", (await chain.CompleteAsync(Hello, [])).Content);
    }

    [Fact]
    public async Task A_rate_limit_with_a_retry_after_rests_the_provider_for_that_long_and_a_success_restores_it()
    {
        var calls = 0;
        var limited = new FakeProvider((n, _) => ++calls == 1
            ? throw new LlmException("x", LlmFailureKind.Transient) { Category = LlmFailureCategory.RateLimited, RetryAfter = TimeSpan.FromMilliseconds(400) }
            : Task.FromResult(new LlmResponse("from first", [], "m")));
        var second = FakeProvider.Says("from second");
        var chain = new FailoverLlmClient([Entry("first", limited), Entry("second", second)], rest: TimeSpan.FromMilliseconds(10));

        Assert.Equal("from second", (await chain.CompleteAsync(Hello, [])).Content);
        Assert.Equal("from second", (await chain.CompleteAsync(Hello, [])).Content); // still inside the announced reset
        Assert.Equal(1, limited.Calls);
        await Task.Delay(500);
        Assert.Equal("from first", (await chain.CompleteAsync(Hello, [])).Content);
    }

    // ---- adapters ----

    private sealed class Capture(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request;
        public string? Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private const string Ok = "{\"model\":\"m\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"OK\"}}]}";

    [Fact]
    public async Task The_cloudflare_adapter_posts_to_the_account_endpoint_with_a_bearer_token_and_never_leaks_it()
    {
        Assert.True(LlmSettings.TryLoadSelected(
            Env(("JARVIS_LLM_PROVIDER", "cloudflare"), ("CLOUDFLARE_ACCOUNT_ID", Account), ("CLOUDFLARE_API_TOKEN", "SECRET-T")), out var settings, out _));
        var handler = new Capture(HttpStatusCode.OK, Ok);
        var client = LlmClientFactory.Create(new HttpClient(handler), settings);

        var response = await client.CompleteAsync(Hello, [Tool("fs_list")]);

        Assert.Equal("OK", response.Content);
        Assert.Equal($"https://api.cloudflare.com/client/v4/accounts/{Account}/ai/v1/chat/completions", handler.Request!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Request.Headers.Authorization!.Scheme);
        Assert.Contains("@cf/zai-org/glm-4.7-flash", handler.Body);
        Assert.DoesNotContain("SECRET-T", handler.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "AuthenticationFailed")]
    [InlineData(HttpStatusCode.TooManyRequests, "RateLimited")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "ProviderUnavailable")]
    public async Task The_cerebras_adapter_maps_failures_to_structured_categories_without_provider_text(HttpStatusCode status, string category)
    {
        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "cerebras"), ("CEREBRAS_API_KEY", "SECRET-C")), out var settings, out _));
        var client = LlmClientFactory.Create(new HttpClient(new Capture(status, "{\"error\":{\"message\":\"SECRET PROVIDER TEXT SECRET-C\"}}")), settings);

        var failure = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Hello, []));

        Assert.Equal(category, failure.Category.ToString());
        Assert.DoesNotContain("SECRET", failure.Message);
        Assert.DoesNotContain("SECRET", failure.Detail ?? string.Empty);
        Assert.Contains("Cerebras", failure.Message);
    }

    [Fact]
    public async Task A_rate_limit_response_carries_the_announced_retry_after()
    {
        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "cerebras"), ("CEREBRAS_API_KEY", "c")), out var settings, out _));
        var client = LlmClientFactory.Create(new HttpClient(new RetryAfterHandler()), settings);

        var failure = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Hello, []));

        Assert.Equal(TimeSpan.FromSeconds(30), failure.RetryAfter);
    }

    private sealed class RetryAfterHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return Task.FromResult(response);
        }
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        public readonly List<(string Host, string Body)> Calls = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.RequestUri!.Host, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return request.RequestUri.Host.Contains("groq", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"model\":\"some/free-model:free\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"fs_list\",\"arguments\":\"{}\"}}]}}]}"),
                };
        }
    }

    [Fact]
    public async Task A_tool_request_reaches_the_openrouter_free_router_when_groq_is_rate_limited()
    {
        var env = Env(("GROQ_API_KEY", "g"), ("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", "openrouter/free"));
        Assert.True(LlmSettings.TryLoadChain(env, out var chain, out _));
        var handler = new RoutingHandler();
        var http = new HttpClient(handler);
        var client = LlmClientFactory.CreateChain(chain, s => LlmClientFactory.Create(http, s));

        var response = await client.CompleteAsync(Hello, [Tool("fs_list")]);

        Assert.Equal("fs_list", Assert.Single(response.ToolCalls).Name);
        var openRouter = Assert.Single(handler.Calls, c => c.Host.Contains("openrouter", StringComparison.Ordinal));
        Assert.Contains("\"model\":\"openrouter/free\"", openRouter.Body);
        Assert.Contains("\"tools\"", openRouter.Body);
        Assert.DoesNotContain("allow_paid", openRouter.Body);
    }

    [Fact]
    public void The_free_router_is_the_default_and_an_explicit_free_model_still_wins()
    {
        Assert.True(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "o")), out var router, out _));
        Assert.Equal("openrouter/free", router.Model);
        Assert.True(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", "vendor/model:free")), out var pinned, out _));
        Assert.Equal("vendor/model:free", pinned.Model);
        Assert.False(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", "vendor/paid-model")), out _, out _));
    }

    // ---- diagnostics ----

    [Fact]
    public async Task The_diagnostic_line_carries_the_request_shape_and_never_a_secret()
    {
        var lines = new List<string>();
        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "groq"), ("GROQ_API_KEY", "SECRET-G")), out var settings, out _));
        var client = LlmClientFactory.CreateChain([settings], s => LlmClientFactory.Create(new HttpClient(new Capture(HttpStatusCode.TooManyRequests, "{}")), s), lines.Add);

        await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync([new ChatMessage(ChatRole.User, "private owner text")], [Tool("fs_list")]));

        var line = Assert.Single(lines);
        Assert.Contains("RateLimited", line);
        Assert.Contains("tools=1", line);
        Assert.Contains("input_tok~", line);
        Assert.DoesNotContain("SECRET", line);
        Assert.DoesNotContain("private owner text", line);
    }

    // ---- capacity simulation (no real calls) ----

    private sealed class Recorder(params Func<IReadOnlyList<ChatMessage>, LlmResponse>[] script) : ILlmClient
    {
        private int _next;
        public readonly List<(int Tokens, int SchemaTokens, int Tools)> Requests = [];

        public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
        {
            Requests.Add((RequestSize.Tokens(messages, tools), RequestSize.SchemaTokens(tools), tools.Count));
            return Task.FromResult(script[Math.Min(_next++, script.Length - 1)](messages));
        }
    }

    private static ToolRegistry RealRegistry() => WindowsTools.CreateRegistry(new StatusStub(), new FakeExecutor(), new RecordingProcesses(), 999, TestApps.Catalog);

    [Fact]
    public async Task A_three_turn_read_only_agent_workflow_stays_far_below_groqs_per_minute_budget_and_never_sends_the_whole_registry()
    {
        var registry = RealRegistry();
        var total = registry.LlmDefinitions.Count;
        var model = new Recorder(
            _ => new LlmResponse(null, [new ToolCall("c1", "fs_search", "{\"root\":\"Downloads\",\"sort\":\"largest\",\"limit\":5}")], "m"),
            _ => new LlmResponse(null, [new ToolCall("c2", "fs_info", "{\"path\":\"Downloads\"}")], "m"),
            _ => new LlmResponse("These are the largest; review the installers first.", [], "m"));
        var brain = new BrainService(model, registry, new AutoGate(false));

        var reply = await brain.RespondAsync("Find the largest files in Downloads and tell me which ones are worth reviewing.");

        Assert.Equal(3, model.Requests.Count);
        Assert.All(model.Requests, r =>
        {
            Assert.True(r.Tools > 0 && r.Tools < total, $"tools {r.Tools} of {total}");
            Assert.True(r.SchemaTokens <= ToolFamilies.SchemaBudgetCharacters / RequestSize.CharactersPerToken);
            Assert.True(r.Tokens < 6500, $"{r.Tokens} tokens in one request");
        });

        // Groq's free plan: 8k tokens a minute. Three turns of this workflow stay well under one minute's worth each.
        Assert.True(model.Requests.Sum(r => r.Tokens) < 3 * 6500);
        Assert.NotNull(reply.Text);
    }

    [Fact]
    public async Task A_three_turn_knowledge_conversation_never_carries_a_schema_and_stays_small()
    {
        var model = new Recorder(_ => new LlmResponse("a", [], "m"));
        var brain = new BrainService(model, RealRegistry(), new AutoGate(false));

        await brain.RespondAsync("اشرح باختصار ما هو المعالج CPU");
        await brain.RespondAsync("اشرح لي الفرق بين RAM و ROM");
        await brain.RespondAsync("Explain how a hard drive works");

        Assert.Equal(3, model.Requests.Count);
        Assert.All(model.Requests, r =>
        {
            Assert.Equal(0, r.Tools);
            Assert.True(r.Tokens < 1500);
        });
    }

    [Fact]
    public async Task No_realistic_owner_request_ever_carries_the_whole_registry()
    {
        var registry = RealRegistry();
        var total = registry.LlmDefinitions.Count;
        string[] requests =
        [
            "شن أكبر الملفات في Downloads؟", "افتح الحاسبة", "ارفع الصوت", "كم البطارية", "hello", "اعمل لي الشي اللي تكلمنا عنه",
            "copy the file, open the app, set the volume, remind me, remember this and show the battery", "سكر النافذة واضغط الزر وانزل",
        ];
        foreach (var request in requests)
        {
            var model = new Recorder(_ => new LlmResponse("{\"needs_tools\": true, \"families\": [\"files\", \"pc_controls\", \"windows_ui\", \"scheduling\"]}", [], "m"));
            var brain = new BrainService(model, registry, new AutoGate(false));

            await brain.RespondAsync(request);

            Assert.All(model.Requests, r => Assert.True(r.Tools < total, request));
        }
    }
}
