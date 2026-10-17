using System.Net;
using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

public class LlmProviderSelectionTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] values) =>
        name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    [Fact]
    public void Gemini_can_be_selected_with_a_free_tier_model()
    {
        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "gemini"), ("GEMINI_API_KEY", "g-key")), out var settings, out _));
        Assert.Equal(LlmProvider.Gemini, settings.Provider);
        Assert.Equal("gemini-flash-latest", settings.Model);
        Assert.IsType<GeminiLlmClient>(LlmClientFactory.Create(new HttpClient(), settings));
    }

    [Fact]
    public void Explicit_gemini_uses_its_own_model_variable_and_ignores_the_openrouter_one()
    {
        Assert.True(LlmSettings.TryLoadSelected(
            Env(("JARVIS_LLM_PROVIDER", " Gemini "), ("GEMINI_API_KEY", "g"), ("JARVIS_GEMINI_MODEL", "gemini-x"), ("JARVIS_LLM_MODEL", "some/other")), out var settings, out _));
        Assert.Equal(LlmProvider.Gemini, settings.Provider);
        Assert.Equal("gemini-x", settings.Model);
    }

    [Fact]
    public void Explicit_openrouter_keeps_its_existing_behavior()
    {
        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "openrouter"), ("OPENROUTER_API_KEY", "o"), ("JARVIS_LLM_MODEL", "m/x:free")), out var settings, out _));
        Assert.Equal(LlmProvider.OpenRouter, settings.Provider);
        Assert.Equal("m/x:free", settings.Model);
        Assert.IsType<OpenRouterLlmClient>(LlmClientFactory.Create(new HttpClient(), settings));
    }

    [Fact]
    public void An_unknown_provider_or_a_missing_key_is_a_clear_configuration_error()
    {
        Assert.False(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "gpt"), ("GROQ_API_KEY", "g")), out _, out var unknown));
        Assert.Contains("JARVIS_LLM_PROVIDER", unknown);
        Assert.Contains("groq", unknown);

        Assert.False(LlmSettings.TryLoadSelected(Env(("OPENROUTER_API_KEY", "o")), out _, out var noGroq));
        Assert.Contains("GROQ_API_KEY", noGroq);

        Assert.False(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "gemini"), ("GROQ_API_KEY", "q")), out _, out var noGemini));
        Assert.Contains("GEMINI_API_KEY", noGemini);

        Assert.False(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "openrouter"), ("GROQ_API_KEY", "g")), out _, out var noOpenRouter));
        Assert.Contains("OPENROUTER_API_KEY", noOpenRouter);
    }

    [Fact]
    public void The_key_never_appears_in_the_settings_text_and_the_brain_knows_no_provider()
    {
        Assert.True(LlmSettings.TryLoadSelected(Env(("JARVIS_LLM_PROVIDER", "gemini"), ("GEMINI_API_KEY", "AIza-SECRET-VALUE")), out var settings, out _));
        Assert.DoesNotContain("AIza-SECRET-VALUE", settings.ToString());
        Assert.DoesNotContain(typeof(BrainService).Assembly.GetTypes(), t => t.Name.Contains("Gemini", StringComparison.OrdinalIgnoreCase) || t.Name.Contains("OpenRouter", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void No_api_key_is_embedded_in_the_sources()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !Directory.Exists(Path.Combine(root, "src")))
        {
            root = Path.GetDirectoryName(root);
        }

        Assert.NotNull(root);
        var pattern = new System.Text.RegularExpressions.Regex(@"AIza[0-9A-Za-z_\-]{30,}|sk-or-v1-[0-9a-f]{20,}");
        var hits = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && pattern.IsMatch(File.ReadAllText(f)));
        Assert.Empty(hits);
    }
}

public class GeminiClientTests
{
    private const string Key = "AIza-TEST-SECRET-KEY";

    private sealed class FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public readonly List<(Uri Uri, string Key, string Body)> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!, request.Headers.GetValues("x-goog-api-key").Single(), body));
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
            throw new HttpRequestException($"connection failed for https://x/?key={Key}");
    }

    private static LlmSettings Settings()
    {
        Assert.True(LlmSettings.TryLoadSelected(n => n switch { "GEMINI_API_KEY" => Key, "JARVIS_LLM_PROVIDER" => "gemini", _ => null }, out var settings, out _));
        return settings;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body) };

    private static GeminiLlmClient Client(HttpMessageHandler handler, TimeSpan? timeout = null) => new(new HttpClient(handler), Settings(), timeout);

    private static readonly LlmToolDefinition[] Tools =
    [
        new("get_system_status", "status", "{\"type\":\"object\",\"properties\":{},\"required\":[],\"additionalProperties\":false}"),
        new("open_application", "open", "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"maxLength\":64}},\"required\":[\"name\"],\"additionalProperties\":false}"),
    ];

    private static readonly ChatMessage[] Hello = [new(ChatRole.System, "be JARVIS"), new(ChatRole.User, "مرحبا")];

    [Fact]
    public async Task A_plain_text_answer_is_returned_and_the_key_is_only_in_the_header()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"أهلا \"},{\"text\":\"بك\"}]}}],\"modelVersion\":\"gemini-2.5-flash\"}"));
        var response = await Client(handler).CompleteAsync(Hello, Tools);

        Assert.Equal("أهلا بك", response.Content);
        Assert.Empty(response.ToolCalls);
        Assert.Equal("gemini-2.5-flash", response.Model);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(Key, request.Key);
        Assert.DoesNotContain(Key, request.Uri.ToString());
        Assert.DoesNotContain(Key, request.Body);
        Assert.EndsWith("/models/gemini-flash-latest:generateContent", request.Uri.AbsolutePath);
    }

    [Fact]
    public async Task The_request_carries_system_instruction_history_and_clean_function_declarations()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"ok\"}]}}]}"));
        await Client(handler).CompleteAsync(Hello, Tools);

        using var body = JsonDocument.Parse(handler.Requests.Single().Body);
        var root = body.RootElement;
        Assert.Equal("be JARVIS", root.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        var contents = root.GetProperty("contents");
        Assert.Equal(1, contents.GetArrayLength());
        Assert.Equal("user", contents[0].GetProperty("role").GetString());
        var declarations = root.GetProperty("tools")[0].GetProperty("functionDeclarations");
        Assert.False(declarations[0].TryGetProperty("parameters", out _));
        var open = declarations[1].GetProperty("parameters");
        Assert.False(open.TryGetProperty("additionalProperties", out _));
        Assert.Equal("name", open.GetProperty("required")[0].GetString());
    }

    [Fact]
    public async Task One_and_several_tool_calls_become_tool_calls_with_their_arguments()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK,
            "{\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"open_application\",\"args\":{\"name\":\"notepad\"}}},{\"functionCall\":{\"name\":\"get_system_status\",\"args\":{}}}]}}]}"));
        var response = await Client(handler).CompleteAsync(Hello, Tools);

        Assert.Null(response.Content);
        Assert.Equal(["open_application", "get_system_status"], response.ToolCalls.Select(c => c.Name));
        Assert.Equal("notepad", JsonDocument.Parse(response.ToolCalls[0].ArgumentsJson).RootElement.GetProperty("name").GetString());
        Assert.Equal(2, response.ToolCalls.Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public async Task Tool_results_round_trip_as_function_responses_in_one_content_with_the_right_names()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"done\"}]}}]}"));
        ChatMessage[] history =
        [
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "do both"),
            new(ChatRole.Assistant, null, [new ToolCall("gemini_1_a", "get_system_status", "{}"), new ToolCall("gemini_2_b", "open_application", "{\"name\":\"notepad\"}")]),
            new(ChatRole.Tool, "{\"cpu\":4}", null, "gemini_1_a"),
            new(ChatRole.Tool, "not json", null, "gemini_2_b"),
        ];
        await Client(handler).CompleteAsync(history, Tools);

        using var body = JsonDocument.Parse(handler.Requests.Single().Body);
        var contents = body.RootElement.GetProperty("contents");
        Assert.Equal(["user", "model", "user"], Enumerable.Range(0, contents.GetArrayLength()).Select(i => contents[i].GetProperty("role").GetString()));
        Assert.Equal(2, contents[1].GetProperty("parts").GetArrayLength());
        var results = contents[2].GetProperty("parts");
        Assert.Equal("get_system_status", results[0].GetProperty("functionResponse").GetProperty("name").GetString());
        Assert.Equal(4, results[0].GetProperty("functionResponse").GetProperty("response").GetProperty("cpu").GetInt32());
        Assert.Equal("open_application", results[1].GetProperty("functionResponse").GetProperty("name").GetString());
        Assert.Equal("not json", results[1].GetProperty("functionResponse").GetProperty("response").GetProperty("result").GetString());
    }

    [Fact]
    public async Task Thought_signatures_are_kept_by_the_client_and_returned_with_the_matching_function_call()
    {
        var step = 0;
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, step++ == 0
            ? "{\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"get_system_status\",\"args\":{}},\"thoughtSignature\":\"SIG-1\"}]}}]}"
            : "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"ok\"}]}}]}"));
        var client = Client(handler);
        var first = await client.CompleteAsync(Hello, Tools);
        Assert.DoesNotContain("SIG-1", first.ToolCalls[0].ArgumentsJson);

        ChatMessage[] history = [.. Hello, new(ChatRole.Assistant, null, first.ToolCalls), new(ChatRole.Tool, "{}", null, first.ToolCalls[0].Id)];
        await client.CompleteAsync(history, Tools);

        using var body = JsonDocument.Parse(handler.Requests[1].Body);
        Assert.Equal("SIG-1", body.RootElement.GetProperty("contents")[1].GetProperty("parts")[0].GetProperty("thoughtSignature").GetString());
    }

    [Fact]
    public async Task A_demand_spike_503_is_retried_once_because_the_call_has_no_side_effects()
    {
        var calls = 0;
        var handler = new FakeHandler((_, _) => ++calls == 1
            ? Json(HttpStatusCode.ServiceUnavailable, "{}")
            : Json(HttpStatusCode.OK, "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"fine\"}]}}]}"));
        Assert.Equal("fine", (await Client(handler).CompleteAsync(Hello, Tools)).Content);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("{\"candidates\":[]}")]
    [InlineData("{\"candidates\":[{\"content\":{\"parts\":[]}}]}")]
    [InlineData("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"  \"}]}}]}")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"SAFETY\"}]}")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not json at all")]
    public async Task An_empty_or_malformed_response_is_a_recoverable_error(string body)
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, body));
        await Assert.ThrowsAsync<LlmException>(() => Client(handler).CompleteAsync(Hello, Tools));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}", "GEMINI_API_KEY")]
    [InlineData(HttpStatusCode.Forbidden, "{}", "GEMINI_API_KEY")]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"API key not valid. Please pass a valid API key.\",\"status\":\"INVALID_ARGUMENT\"}}", "GEMINI_API_KEY")]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error\":{\"message\":\"quota\"}}", "rate limiting")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"message\":\"overloaded\"}}", "service error")]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"bad schema AIza-TEST-SECRET-KEY\"}}", "rejected the request")]
    public async Task Api_errors_become_safe_messages_that_never_contain_the_key(HttpStatusCode status, string body, string expected)
    {
        var handler = new FakeHandler((_, _) => Json(status, body));
        var failure = await Assert.ThrowsAsync<LlmException>(() => Client(handler).CompleteAsync(Hello, Tools));
        Assert.Contains(expected, failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
    }

    [Fact]
    public async Task A_timeout_is_a_recoverable_error_and_a_network_failure_never_leaks_the_key()
    {
        var slow = await Assert.ThrowsAsync<LlmException>(() => Client(new StallingHandler(), TimeSpan.FromMilliseconds(50)).CompleteAsync(Hello, Tools));
        Assert.Contains("too long", slow.Message);

        var down = await Assert.ThrowsAsync<LlmException>(() => Client(new FailingHandler()).CompleteAsync(Hello, Tools));
        Assert.DoesNotContain(Key, down.Message);
        Assert.DoesNotContain(Key, down.ToString());
    }

    [Fact]
    public async Task The_same_brain_runs_a_tool_loop_over_gemini()
    {
        var step = 0;
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, step++ == 0
            ? "{\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"is_process_running\",\"args\":{\"name\":\"notepad\"}}}]}}]}"
            : "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Notepad is not running\"}]}}]}"));
        var executor = new FakeExecutor();
        var registry = WindowsTools.CreateRegistry(new StatusStub(), executor, new RecordingProcesses(), 999, TestApps.Catalog);
        var brain = new BrainService(Client(handler), registry, new AutoGate(false));

        var reply = await brain.RespondAsync("هل Notepad شغال؟");

        Assert.False(reply.Failed);
        Assert.Equal("Notepad is not running", reply.Text);
        Assert.Equal(1, reply.ToolCallsHandled);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("functionResponse", handler.Requests[1].Body);
        Assert.Empty(executor.Calls);
    }

    [Fact]
    public async Task A_provider_failure_is_a_recoverable_brain_error_and_the_conversation_continues()
    {
        var fail = true;
        var handler = new FakeHandler((_, _) => fail
            ? Json(HttpStatusCode.TooManyRequests, "{}")
            : Json(HttpStatusCode.OK, "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"back\"}]}}]}"));
        var brain = new BrainService(Client(handler), WindowsTools.CreateRegistry(new StatusStub(), new FakeExecutor(), new RecordingProcesses(), 999, TestApps.Catalog), new AutoGate(false));

        var failed = await brain.RespondAsync("hi");
        Assert.True(failed.Failed);
        Assert.DoesNotContain(Key, failed.Text);

        fail = false;
        Assert.Equal("back", (await brain.RespondAsync("hi again")).Text);
    }
}
