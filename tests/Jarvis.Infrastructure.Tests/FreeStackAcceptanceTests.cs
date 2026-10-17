using System.Net;
using Jarvis.Brain;
using Jarvis.Infrastructure.Llm;

namespace Jarvis.Infrastructure.Tests;

/// <summary>The free provider stack under controlled responses (never the owner's keys): who answers when, and that nothing paid can be chosen.</summary>
public class FreeStackAcceptanceTests
{
    private const string Account = "0123456789abcdef0123456789abcdef";

    private static readonly IReadOnlyList<ChatMessage> Ask = [new(ChatRole.User, "list files")];

    private static readonly IReadOnlyList<LlmToolDefinition> Tools = [new("fs_list", "d", "{}")];

    private static Func<string, string?> Env(params (string Key, string Value)[] pairs)
    {
        var map = pairs.ToDictionary(p => p.Key, p => p.Value);
        return key => map.GetValueOrDefault(key);
    }

    private static readonly (string, string)[] Credentials =
    [
        ("GROQ_API_KEY", "g"), ("CLOUDFLARE_ACCOUNT_ID", Account), ("CLOUDFLARE_API_TOKEN", "t"), ("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", "openrouter/free"),
    ];

    private const string ToolAnswer = "{\"model\":\"m\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"fs_list\",\"arguments\":\"{}\"}}]}}]}";

    // Answers per provider host; records who was asked and with which model.
    private sealed class Stack(Func<string, HttpStatusCode> status) : HttpMessageHandler
    {
        public readonly List<(string Host, string Body)> Calls = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            Calls.Add((host, await request.Content!.ReadAsStringAsync(cancellationToken)));
            var code = status(host);
            return new HttpResponseMessage(code) { Content = new StringContent(code == HttpStatusCode.OK ? ToolAnswer : "{\"error\":{\"message\":\"SECRET PROVIDER TEXT\"}}") };
        }
    }

    private static ILlmClient Chain(Stack stack, params (string, string)[] extra)
    {
        Assert.True(LlmSettings.TryLoadChain(Env([.. Credentials, .. extra]), out var chain, out _));
        var http = new HttpClient(stack);
        return LlmClientFactory.CreateChain(chain, s => LlmClientFactory.Create(http, s));
    }

    private static string[] Hosts(Stack stack) => [.. stack.Calls.Select(c => c.Host.Split('.')[^2])];

    [Fact]
    public async Task A_when_groq_is_available_groq_answers_alone()
    {
        var stack = new Stack(_ => HttpStatusCode.OK);

        await Chain(stack).CompleteAsync(Ask, Tools);

        Assert.Equal(["groq"], Hosts(stack));
    }

    [Fact]
    public async Task B_and_C_when_groq_is_rate_limited_cloudflare_takes_the_tool_request()
    {
        var stack = new Stack(host => host.Contains("groq") ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK);

        var response = await Chain(stack).CompleteAsync(Ask, Tools);

        Assert.Equal(["groq", "cloudflare"], Hosts(stack));
        Assert.Equal("fs_list", Assert.Single(response.ToolCalls).Name);
        Assert.Contains("@cf/zai-org/glm-4.7-flash", stack.Calls[1].Body);
        Assert.Contains("\"tools\"", stack.Calls[1].Body);
    }

    [Fact]
    public async Task D_when_groq_and_cloudflare_fail_openrouter_free_answers()
    {
        var stack = new Stack(host => host.Contains("openrouter") ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);

        var response = await Chain(stack).CompleteAsync(Ask, Tools);

        Assert.NotEmpty(response.ToolCalls);
        Assert.Equal("openrouter", Hosts(stack)[^1]);
    }

    [Fact]
    public async Task E_a_gemini_that_never_answers_does_not_block_the_chain()
    {
        var hang = new FakeProvider(async (_, _) =>
        {
            await Task.Delay(Timeout.Infinite);
            return new LlmResponse("never", [], "m");
        });
        var chain = new FailoverLlmClient(
            [new LlmProviderEntry("gemini", hang), new LlmProviderEntry("openrouter", FakeProvider.Says("from openrouter"))],
            providerBudget: TimeSpan.FromMilliseconds(200));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var response = await chain.CompleteAsync(Ask, []);

        Assert.Equal("from openrouter", response.Content);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task F_openrouter_uses_the_free_router_and_never_the_hung_nemotron_pin_when_configured_so()
    {
        var stack = new Stack(host => host.Contains("openrouter") ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);

        await Chain(stack).CompleteAsync(Ask, Tools);

        var body = Assert.Single(stack.Calls, c => c.Host.Contains("openrouter")).Body;
        Assert.Contains("\"model\":\"openrouter/free\"", body);
        Assert.DoesNotContain("nemotron", body);
    }

    [Theory]
    [InlineData("anthropic/claude-opus-4")]
    [InlineData("openai/gpt-5")]
    [InlineData("vendor/paid-model")]
    public async Task G_no_paid_openrouter_model_can_be_selected_by_configuration(string model)
    {
        Assert.True(LlmSettings.TryLoadChain(Env(("GROQ_API_KEY", "g"), ("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", model)), out var chain, out _));
        var stack = new Stack(host => host.Contains("groq") ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var http = new HttpClient(stack);
        var client = LlmClientFactory.CreateChain(chain, s => LlmClientFactory.Create(http, s));

        await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Ask, Tools));

        Assert.DoesNotContain(stack.Calls, c => c.Host.Contains("openrouter"));
        Assert.False(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", model)), out _, out var error));
        Assert.DoesNotContain(model, error);
    }

    [Fact]
    public void Every_default_model_is_free_and_cerebras_stays_optional()
    {
        Assert.True(LlmSettings.TryLoadChain(Env(Credentials), out var chain, out _));

        Assert.DoesNotContain(chain, c => c.Provider == LlmProvider.Cerebras);
        Assert.All(chain, c => Assert.True(LlmProviderCapabilities.For(c).FreeTier, c.Provider.ToString()));
        Assert.Equal(["Groq", "Cloudflare", "OpenRouter"], chain.Select(c => c.Provider.ToString()));
    }

    [Fact]
    public async Task Failures_never_surface_provider_text()
    {
        var stack = new Stack(_ => HttpStatusCode.ServiceUnavailable);

        var failure = await Assert.ThrowsAsync<LlmException>(() => Chain(stack).CompleteAsync(Ask, Tools));

        Assert.DoesNotContain("SECRET", failure.Message);
        Assert.Equal(FailoverLlmClient.AllUnavailableMessage, failure.Message);
    }
}
