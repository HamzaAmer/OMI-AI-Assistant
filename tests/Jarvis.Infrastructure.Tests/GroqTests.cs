using System.Net;
using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

public class GroqProviderSelectionTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] values) =>
        name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    [Fact]
    public void Groq_is_the_default_provider()
    {
        Assert.True(LlmSettings.TryLoadSelected(Env(("GROQ_API_KEY", "q-key")), out var settings, out _));
        Assert.Equal(LlmProvider.Groq, settings.Provider);
        Assert.Equal("openai/gpt-oss-120b", settings.Model);
        Assert.IsType<GroqLlmClient>(LlmClientFactory.Create(new HttpClient(), settings));
        Assert.DoesNotContain("q-key", settings.ToString());
    }

    [Fact]
    public void Explicit_groq_uses_its_own_model_variable_only()
    {
        Assert.True(LlmSettings.TryLoadSelected(
            Env(("JARVIS_LLM_PROVIDER", "GROQ"), ("GROQ_API_KEY", "q"), ("JARVIS_GROQ_MODEL", "some/model"), ("JARVIS_LLM_MODEL", "other"), ("JARVIS_GEMINI_MODEL", "g")), out var settings, out _));
        Assert.Equal("some/model", settings.Model);
    }

    [Fact]
    public void Each_provider_is_selected_explicitly_and_a_wrong_key_for_it_is_not_enough()
    {
        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "gemini"), ("GEMINI_API_KEY", "g")), out var gemini, out _));
        Assert.IsType<GeminiLlmClient>(LlmClientFactory.Create(new HttpClient(), gemini));
        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "openrouter"), ("OPENROUTER_API_KEY", "o")), out var openRouter, out _));
        Assert.IsType<OpenRouterLlmClient>(LlmClientFactory.Create(new HttpClient(), openRouter));
        Assert.False(LlmSettings.TryLoadSelected(Env(("GEMINI_API_KEY", "g"), ("OPENROUTER_API_KEY", "o")), out _, out var error));
        Assert.Contains("GROQ_API_KEY", error);
        Assert.False(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "claude"), ("GROQ_API_KEY", "q")), out _, out var unknown));
        Assert.Contains("JARVIS_LLM_PROVIDER", unknown);
    }
}

public class GroqClientTests
{
    private const string Key = "gsk_TEST_SECRET_KEY";

    private sealed class FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public readonly List<(Uri Uri, string? Auth, string Body)> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return respond(request, body);
        }
    }

    private sealed class StallingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException($"connection failed {Key}");
    }

    private static LlmSettings Settings()
    {
        Assert.True(LlmSettings.TryLoadSelected(n => n == "GROQ_API_KEY" ? Key : null, out var settings, out _));
        return settings;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body) };

    private static GroqLlmClient Client(HttpMessageHandler handler, TimeSpan? timeout = null) => new(new HttpClient(handler), Settings(), timeout);

    private static string Choice(string message) => "{\"model\":\"openai/gpt-oss-120b\",\"choices\":[{\"message\":" + message + "}]}";

    private static readonly LlmToolDefinition[] Tools =
    [
        new("get_system_status", "status", "{\"type\":\"object\",\"properties\":{},\"required\":[],\"additionalProperties\":false}"),
        new("open_application", "open", "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"maxLength\":64}},\"required\":[\"name\"],\"additionalProperties\":false}"),
    ];

    private static readonly ChatMessage[] Hello = [new(ChatRole.System, "be JARVIS"), new(ChatRole.User, "مرحبا")];

    [Fact]
    public async Task A_text_answer_is_returned_and_the_key_is_only_the_bearer_header()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, Choice("{\"role\":\"assistant\",\"content\":\"أهلا بك\"}")));
        var response = await Client(handler).CompleteAsync(Hello, Tools);

        Assert.Equal("أهلا بك", response.Content);
        Assert.Empty(response.ToolCalls);
        Assert.Equal("openai/gpt-oss-120b", response.Model);
        var request = Assert.Single(handler.Requests);
        Assert.Equal($"Bearer {Key}", request.Auth);
        Assert.DoesNotContain(Key, request.Uri.ToString());
        Assert.DoesNotContain(Key, request.Body);
        Assert.Equal("/openai/v1/chat/completions", request.Uri.AbsolutePath);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("system", body.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal(2, body.RootElement.GetProperty("tools").GetArrayLength());
    }

    [Fact]
    public async Task Single_and_multiple_tool_calls_keep_their_ids_names_and_arguments()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, Choice(
            "{\"content\":null,\"tool_calls\":[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"open_application\",\"arguments\":\"{\\\"name\\\":\\\"notepad\\\"}\"}},"
            + "{\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"get_system_status\",\"arguments\":\"{}\"}}]}")));
        var response = await Client(handler).CompleteAsync(Hello, Tools);

        Assert.Null(response.Content);
        Assert.Equal(["c1", "c2"], response.ToolCalls.Select(c => c.Id));
        Assert.Equal(["open_application", "get_system_status"], response.ToolCalls.Select(c => c.Name));
        Assert.Equal("notepad", JsonDocument.Parse(response.ToolCalls[0].ArgumentsJson).RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Tool_results_round_trip_with_their_call_ids()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, Choice("{\"content\":\"done\"}")));
        ChatMessage[] history =
        [
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "go"),
            new(ChatRole.Assistant, null, [new ToolCall("c1", "get_system_status", "{}")]),
            new(ChatRole.Tool, "{\"cpu\":4}", null, "c1"),
        ];
        await Client(handler).CompleteAsync(history, Tools);

        using var body = JsonDocument.Parse(handler.Requests.Single().Body);
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal("c1", messages[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("tool", messages[3].GetProperty("role").GetString());
        Assert.Equal("c1", messages[3].GetProperty("tool_call_id").GetString());
    }

    [Theory]
    [InlineData("{\"choices\":[]}")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\"  \"}}]}")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":null,\"tool_calls\":[]}}]}")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task An_empty_or_malformed_response_is_a_recoverable_error(string body)
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, body));
        await Assert.ThrowsAsync<LlmException>(() => Client(handler).CompleteAsync(Hello, Tools));
    }

    [Fact]
    public async Task A_malformed_tool_call_is_passed_on_for_the_registry_to_reject()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, Choice(
            "{\"content\":null,\"tool_calls\":[{\"function\":{\"name\":\"open_application\",\"arguments\":\"{not json\"}}]}")));
        var call = Assert.Single((await Client(handler).CompleteAsync(Hello, Tools)).ToolCalls);
        Assert.Equal("call_1", call.Id);
        Assert.Equal("{not json", call.ArgumentsJson);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}", "GROQ_API_KEY")]
    [InlineData(HttpStatusCode.Forbidden, "{}", "GROQ_API_KEY")]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error\":{\"message\":\"Rate limit reached\"}}", "rate limiting")]
    [InlineData(HttpStatusCode.InternalServerError, "{}", "service error")]
    [InlineData(HttpStatusCode.BadGateway, "{}", "service error")]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"x\",\"code\":\"tool_use_failed\"}}", "malformed tool call")]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"bad gsk_TEST_SECRET_KEY value\"}}", "rejected the request")]
    public async Task Api_errors_become_safe_messages_that_never_contain_the_key(HttpStatusCode status, string body, string expected)
    {
        var handler = new FakeHandler((_, _) => Json(status, body));
        var failure = await Assert.ThrowsAsync<LlmException>(() => Client(handler).CompleteAsync(Hello, Tools));
        Assert.Contains(expected, failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
    }

    [Fact]
    public async Task A_timeout_is_recoverable_and_a_network_failure_never_leaks_the_key()
    {
        var slow = await Assert.ThrowsAsync<LlmException>(() => Client(new StallingHandler(), TimeSpan.FromMilliseconds(50)).CompleteAsync(Hello, Tools));
        Assert.Contains("too long", slow.Message);

        var down = await Assert.ThrowsAsync<LlmException>(() => Client(new FailingHandler()).CompleteAsync(Hello, Tools));
        Assert.DoesNotContain(Key, down.ToString());
    }

    [Fact]
    public async Task A_short_rate_limit_wait_is_honored_once_but_a_long_one_is_reported()
    {
        var calls = 0;
        var handler = new FakeHandler((_, _) =>
        {
            if (++calls > 1)
            {
                return Json(HttpStatusCode.OK, Choice("{\"content\":\"fine\"}"));
            }

            var limited = Json(HttpStatusCode.TooManyRequests, "{}");
            limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return limited;
        });
        Assert.Equal("fine", (await Client(handler).CompleteAsync(Hello, Tools)).Content);
        Assert.Equal(2, handler.Requests.Count);

        var long_ = new FakeHandler((_, _) =>
        {
            var limited = Json(HttpStatusCode.TooManyRequests, "{}");
            limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
            return limited;
        });
        await Assert.ThrowsAsync<LlmException>(() => Client(long_).CompleteAsync(Hello, Tools));
        Assert.Single(long_.Requests);
    }

    [Fact]
    public async Task A_503_is_retried_once()
    {
        var calls = 0;
        var handler = new FakeHandler((_, _) => ++calls == 1 ? Json(HttpStatusCode.ServiceUnavailable, "{}") : Json(HttpStatusCode.OK, Choice("{\"content\":\"fine\"}")));
        Assert.Equal("fine", (await Client(handler).CompleteAsync(Hello, Tools)).Content);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task The_same_brain_runs_a_protected_tool_flow_over_groq_and_a_provider_failure_is_recoverable()
    {
        var step = 0;
        var handler = new FakeHandler((_, _) => step++ switch
        {
            0 => Json(HttpStatusCode.OK, Choice("{\"content\":null,\"tool_calls\":[{\"id\":\"c1\",\"function\":{\"name\":\"terminate_process\",\"arguments\":\"{\\\"name\\\":\\\"notepad\\\"}\"}}]}")),
            1 => Json(HttpStatusCode.OK, Choice("{\"content\":\"Cancelled\"}")),
            2 => Json(HttpStatusCode.TooManyRequests, "{}"),
            _ => Json(HttpStatusCode.OK, Choice("{\"content\":\"back\"}")),
        });
        var executor = new FakeExecutor();
        var gate = new AutoGate(false);
        var brain = new BrainService(Client(handler), WindowsTools.CreateRegistry(new StatusStub(), executor, new RecordingProcesses(new ProcessInfo("notepad", 4242, 1, 1)), 999, TestApps.Catalog), gate);

        var denied = await brain.RespondAsync("افتح Notepad");
        Assert.Equal("Cancelled", denied.Text);
        Assert.Equal(1, gate.Asked);
        Assert.Empty(executor.Calls);

        var failed = await brain.RespondAsync("اشرح hi");
        Assert.True(failed.Failed);
        Assert.DoesNotContain(Key, failed.Text);
        Assert.Equal("back", (await brain.RespondAsync("اشرح hi again")).Text);
    }
}
