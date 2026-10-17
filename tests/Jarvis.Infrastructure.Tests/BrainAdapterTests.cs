using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Host;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

public class LlmSettingsTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] values) =>
        name => values.FirstOrDefault(v => v.Name == name).Value;

    [Fact]
    public void A_missing_or_blank_key_is_a_clear_error_that_names_the_variable()
    {
        Assert.False(LlmSettings.TryLoad(Env(), out var settings, out var error));
        Assert.Null(settings);
        Assert.Contains("OPENROUTER_API_KEY", error);
        Assert.False(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "   ")), out _, out var blank));
        Assert.Contains("OPENROUTER_API_KEY", blank);
    }

    [Fact]
    public void The_model_defaults_to_openrouter_free_and_can_be_overridden()
    {
        Assert.True(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "k-123")), out var defaults, out _));
        Assert.Equal("openrouter/free", defaults!.Model);
        Assert.Equal("https://openrouter.ai/api/v1", defaults.BaseUrl);
        Assert.True(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "k-123"), ("JARVIS_LLM_MODEL", " some/model:free ")), out var custom, out _));
        Assert.Equal("some/model:free", custom!.Model);
        Assert.True(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "k-123"), ("JARVIS_LLM_MODEL", "")), out var empty, out _));
        Assert.Equal("openrouter/free", empty!.Model);
    }

    [Fact]
    public void The_key_never_appears_in_text_forms_of_the_settings()
    {
        Assert.True(LlmSettings.TryLoad(Env(("OPENROUTER_API_KEY", "sk-or-SECRET-VALUE")), out var settings, out _));
        Assert.DoesNotContain("SECRET", settings!.ToString());
    }
}

public class OpenRouterClientTests
{
    private const string Key = "sk-or-SECRET-VALUE";

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        public string? LastBody;
        public HttpRequestMessage? LastRequest;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }

    private static OpenRouterLlmClient Client(FakeHandler handler, string model = "openrouter/free")
    {
        Assert.True(LlmSettings.TryLoad(n => n == "OPENROUTER_API_KEY" ? Key : n == "JARVIS_LLM_MODEL" ? model : null, out var settings, out _));
        return new OpenRouterLlmClient(new HttpClient(handler), settings!);
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static readonly ChatMessage[] Hello = [new(ChatRole.System, "sys"), new(ChatRole.User, "مرحبا")];
    private static readonly LlmToolDefinition[] OneTool = [new("get_system_status", "Status.", "{\"type\":\"object\",\"properties\":{}}")];

    [Fact]
    public async Task The_request_advertises_tools_the_model_and_the_key_only_in_the_header()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, "{\"model\":\"vendor/real-model\",\"choices\":[{\"message\":{\"content\":\"hi\"}}]}"));
        var response = await Client(handler).CompleteAsync(Hello, OneTool);

        Assert.Equal("hi", response.Content);
        Assert.Equal("vendor/real-model", response.Model);
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
        Assert.Equal(Key, handler.LastRequest.Headers.Authorization.Parameter);
        Assert.DoesNotContain(Key, handler.LastBody);

        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("openrouter/free", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("get_system_status", body.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("function", body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Equal("مرحبا", body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task A_configured_model_is_sent()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"x\"}}]}"));
        await Client(handler, "my/model:free").CompleteAsync(Hello, []);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("my/model:free", body.RootElement.GetProperty("model").GetString());
        Assert.False(body.RootElement.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task Tool_calls_in_the_response_are_parsed_and_tool_results_are_sent_back_correctly()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK,
            "{\"choices\":[{\"message\":{\"content\":null,\"tool_calls\":[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"get_system_status\",\"arguments\":\"{}\"}}]}}]}"));
        var response = await Client(handler).CompleteAsync(Hello, OneTool);
        var call = Assert.Single(response.ToolCalls);
        Assert.Equal(("c1", "get_system_status", "{}"), (call.Id, call.Name, call.ArgumentsJson));

        ChatMessage[] followUp =
        [
            new(ChatRole.User, "q"),
            new(ChatRole.Assistant, null, [call]),
            new(ChatRole.Tool, "{\"ok\":1}", null, "c1"),
        ];
        await Client(handler).CompleteAsync(followUp, OneTool);
        using var body = JsonDocument.Parse(handler.LastBody!);
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal("c1", messages[1].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("tool", messages[2].GetProperty("role").GetString());
        Assert.Equal("c1", messages[2].GetProperty("tool_call_id").GetString());
    }

    [Fact]
    public async Task A_malformed_tool_call_is_passed_on_for_the_registry_to_reject()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"tool_calls\":[{\"function\":{}},{\"id\":\"x\"}]}}]}"));
        var response = await Client(handler).CompleteAsync(Hello, OneTool);
        Assert.Equal(2, response.ToolCalls.Count);
        Assert.All(response.ToolCalls, c => Assert.Equal(string.Empty, c.Name));
        Assert.All(response.ToolCalls, c => Assert.False(string.IsNullOrEmpty(c.Id)));
    }

    [Theory]
    [InlineData(401, "rejected the API key")]
    [InlineData(403, "rejected the API key")]
    [InlineData(402, "insufficient credits")]
    [InlineData(429, "rate limiting")]
    [InlineData(500, "service error")]
    [InlineData(503, "service error")]
    [InlineData(400, "rejected the request")]
    public async Task Http_failures_become_safe_messages_that_never_contain_the_key(int status, string expected)
    {
        var handler = new FakeHandler(_ => Json((HttpStatusCode)status, "{\"error\":{\"message\":\"bad things\"}}"));
        var failure = await Assert.ThrowsAsync<LlmException>(() => Client(handler).CompleteAsync(Hello, OneTool));
        Assert.Contains(expected, failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
        Assert.DoesNotContain("SECRET", failure.ToString());
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"choices\":[]}")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\"   \"}}]}")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":null}}]}")]
    [InlineData("{\"error\":{\"message\":\"provider down\"}}")]
    public async Task Malformed_or_empty_model_responses_are_recoverable_errors(string body)
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, body));
        await Assert.ThrowsAsync<LlmException>(() => Client(handler).CompleteAsync(Hello, OneTool));
    }

    [Fact]
    public async Task One_retry_covers_a_failure_before_any_response_and_no_more()
    {
        var calls = 0;
        var flaky = new FakeHandler(_ => ++calls == 1
            ? throw new HttpRequestException("connection reset")
            : Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}"));
        Assert.Equal("ok", (await Client(flaky).CompleteAsync(Hello, OneTool)).Content);
        Assert.Equal(2, flaky.Calls);

        var down = new FakeHandler(_ => throw new HttpRequestException("down"));
        var failure = await Assert.ThrowsAsync<LlmException>(() => Client(down).CompleteAsync(Hello, OneTool));
        Assert.Equal(2, down.Calls);
        Assert.Contains("Could not reach", failure.Message);
    }

    private sealed class StallingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task A_stalled_request_times_out_instead_of_hanging_the_chat()
    {
        Assert.True(LlmSettings.TryLoad(n => n == "OPENROUTER_API_KEY" ? Key : null, out var settings, out _));
        var client = new OpenRouterLlmClient(new HttpClient(new StallingHandler()), settings!, TimeSpan.FromMilliseconds(300));
        var failure = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Hello, OneTool));
        Assert.Contains("too long", failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
    }

    [Fact]
    public async Task A_caller_cancellation_is_not_turned_into_a_model_error()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var handler = new FakeHandler(_ => throw new OperationCanceledException(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler).CompleteAsync(Hello, OneTool, cts.Token));
    }
}

internal sealed class FakeExecutor : IReversibleActionExecutor
{
    public readonly List<(string Tool, string Canonical)> Calls = [];

    public Task<ToolResult> ExecuteAsync(string toolName, ToolArguments approvedArguments, CancellationToken cancellationToken = default)
    {
        Calls.Add((toolName, approvedArguments.Canonical));
        return Task.FromResult(ToolResult.Ok(new { executed = toolName }));
    }
}

public class WindowsToolsTests
{
    private sealed class FakeStatus : ISystemStatusProvider
    {
        public int Reads;

        public SystemStatus Read()
        {
            Reads++;
            return SystemStatus.Create("FAKEPC", "Windows X", 4, 8_000_000_000, 2_000_000_000, TimeSpan.FromHours(5),
                [DriveStatus.Create("C:\\", 1_000_000_000_000, 400_000_000_000)]);
        }
    }

    private sealed class FakeProcesses(params ProcessInfo[] processes) : IProcessOperations
    {
        public readonly List<string> Started = [];
        public readonly List<int> Terminated = [];

        public IReadOnlyList<ProcessInfo> Snapshot() => processes;

        public void Start(string executablePath) => Started.Add(executablePath);

        public bool Terminate(int pid)
        {
            Terminated.Add(pid);
            return true;
        }
    }

    private static ToolValidation.Valid Valid(ToolRegistry registry, string tool, string json = "{}") =>
        Assert.IsType<ToolValidation.Valid>(registry.Validate(new ToolCall("1", tool, json)));

    [Fact]
    public void The_tool_set_is_exactly_the_approved_tools_with_registry_owned_safety()
    {
        var registry = WindowsTools.CreateRegistry(new FakeStatus(), new FakeExecutor(), new FakeProcesses(), null, TestApps.Catalog);
        var expected = new Dictionary<string, ToolSafety>
        {
            ["get_system_status"] = ToolSafety.ReadOnlySafe,
            ["list_processes"] = ToolSafety.ReadOnlySafe,
            ["is_process_running"] = ToolSafety.ReadOnlySafe,
            ["list_fixed_drives"] = ToolSafety.ReadOnlySafe,
            ["find_applications"] = ToolSafety.ReadOnlySafe,
            ["list_installed_applications"] = ToolSafety.ReadOnlySafe,
            ["is_application_running"] = ToolSafety.ReadOnlySafe,
            ["list_open_applications"] = ToolSafety.ReadOnlySafe,
            ["list_application_windows"] = ToolSafety.ReadOnlySafe,
            ["get_active_window"] = ToolSafety.ReadOnlySafe,
            ["get_window_info"] = ToolSafety.ReadOnlySafe,
            ["inspect_window_ui"] = ToolSafety.ReadOnlySafe,
            ["find_ui_element"] = ToolSafety.ReadOnlySafe,
            ["focus_window"] = ToolSafety.LowRiskAction,
            ["minimize_window"] = ToolSafety.LowRiskAction,
            ["maximize_window"] = ToolSafety.LowRiskAction,
            ["restore_window"] = ToolSafety.LowRiskAction,
            ["close_application"] = ToolSafety.ReversibleAction,
            ["invoke_ui_element"] = ToolSafety.ReversibleAction,
            ["set_ui_text"] = ToolSafety.ReversibleAction,
            ["scroll_ui"] = ToolSafety.ReversibleAction,
            ["set_ui_range"] = ToolSafety.ReversibleAction,
            ["get_system_controls"] = ToolSafety.ReadOnlySafe,
            ["get_clipboard_text"] = ToolSafety.ReadOnlySafe,
            ["set_volume"] = ToolSafety.ReversibleAction,
            ["set_brightness"] = ToolSafety.ReversibleAction,
            ["set_radio"] = ToolSafety.ReversibleAction,
            ["set_clipboard_text"] = ToolSafety.ReversibleAction,
            ["clear_clipboard"] = ToolSafety.ReversibleAction,
            ["show_notification"] = ToolSafety.ReversibleAction,
            ["power_action"] = ToolSafety.ReversibleAction,
            ["fs_list"] = ToolSafety.ReadOnlySafe,
            ["fs_info"] = ToolSafety.ReadOnlySafe,
            ["fs_search"] = ToolSafety.ReadOnlySafe,
            ["fs_read_text"] = ToolSafety.ReadOnlySafe,
            ["storage_report"] = ToolSafety.ReadOnlySafe,
            ["recycle_bin"] = ToolSafety.ReadOnlySafe,
            ["archive_list"] = ToolSafety.ReadOnlySafe,
            ["top_processes"] = ToolSafety.ReadOnlySafe,
            ["file_operations"] = ToolSafety.ReadOnlySafe,
            ["fs_create_folder"] = ToolSafety.ReversibleAction,
            ["fs_write_text"] = ToolSafety.ReversibleAction,
            ["fs_copy"] = ToolSafety.ReversibleAction,
            ["fs_move"] = ToolSafety.ReversibleAction,
            ["fs_rename"] = ToolSafety.ReversibleAction,
            ["fs_delete"] = ToolSafety.ReversibleAction,
            ["recycle_restore"] = ToolSafety.ReversibleAction,
            ["recycle_empty"] = ToolSafety.ReversibleAction,
            ["archive_create"] = ToolSafety.ReversibleAction,
            ["archive_extract"] = ToolSafety.ReversibleAction,
            ["fs_open"] = ToolSafety.ReversibleAction,
            ["take_screenshot"] = ToolSafety.ReversibleAction,
            ["send_file"] = ToolSafety.ReversibleAction,
            ["open_application"] = ToolSafety.LowRiskAction,
            ["terminate_process"] = ToolSafety.ReversibleAction,
        };
        Assert.Equal(expected.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)), registry.Tools.OrderBy(t => t.Name).Select(t => (t.Name, t.Safety)));
    }

    [Fact]
    public void There_is_no_shell_command_script_executable_or_pid_tool_or_parameter()
    {
        var registry = WindowsTools.CreateRegistry(new FakeStatus(), new FakeExecutor(), new FakeProcesses(), null, TestApps.Catalog);

        // Files are now a typed, approval-gated surface (delete goes to the Recycle Bin after the owner approves), so those words are
        // allowed. There is still no way to run a program, a script or a command line, and no process id.
        string[] forbidden = ["shell", "powershell", "cmd", "exec", "execute", "run", "command", "script", "format", "shutdown", "reboot", "registry", "install", "download", "kill"];
        Assert.DoesNotContain(registry.Tools, t => t.Name.Split('_').Any(word => forbidden.Contains(word, StringComparer.OrdinalIgnoreCase)));
        Assert.DoesNotContain(
            registry.Tools.SelectMany(t => t.Parameters),
            p => new[] { "pid", "command", "args", "arguments", "exe", "executable", "script", "commandline", "cmdline", "shell" }.Contains(p.Name, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(Enum.GetNames<ToolSafety>().Order(), ["LowRiskAction", "ReadOnlySafe", "ReversibleAction"]);
    }

    [Fact]
    public void Every_tool_schema_forbids_extra_properties()
    {
        var registry = WindowsTools.CreateRegistry(new FakeStatus(), new FakeExecutor(), new FakeProcesses(), null, TestApps.Catalog);
        foreach (var definition in registry.LlmDefinitions)
        {
            using var schema = JsonDocument.Parse(definition.ParametersSchemaJson);
            Assert.False(schema.RootElement.GetProperty("additionalProperties").GetBoolean());
        }
    }

    [Fact]
    public async Task get_system_status_reuses_the_real_provider_and_returns_bounded_structured_data()
    {
        var status = new FakeStatus();
        var registry = WindowsTools.CreateRegistry(status, new FakeExecutor(), new FakeProcesses(), null, TestApps.Catalog);
        var valid = Valid(registry, "get_system_status");
        var result = await valid.Tool.Execute(valid.Arguments, default);
        Assert.True(result.Success);
        Assert.Equal(1, status.Reads);
        using var json = JsonDocument.Parse(result.Content);
        Assert.Equal("FAKEPC", json.RootElement.GetProperty("machine").GetString());
        Assert.Equal(75.0, json.RootElement.GetProperty("memory").GetProperty("usedPercent").GetDouble());
        Assert.Equal(60.0, json.RootElement.GetProperty("drives")[0].GetProperty("usedPercent").GetDouble());
    }

    [Fact]
    public async Task list_fixed_drives_reuses_the_same_status_data()
    {
        var status = new FakeStatus();
        var registry = WindowsTools.CreateRegistry(status, new FakeExecutor(), new FakeProcesses(), null, TestApps.Catalog);
        var valid = Valid(registry, "list_fixed_drives");
        var result = await valid.Tool.Execute(valid.Arguments, default);
        using var json = JsonDocument.Parse(result.Content);
        Assert.Equal("C:\\", json.RootElement.GetProperty("drives")[0].GetProperty("drive").GetString());
        Assert.Equal(1, status.Reads);
    }

    [Fact]
    public async Task list_processes_is_bounded_sorted_grouped_and_has_no_command_lines()
    {
        var many = Enumerable.Range(1, 200).Select(i => new ProcessInfo($"proc{i % 100}", i, i * 1_048_576L, 1)).ToArray();
        var registry = WindowsTools.CreateRegistry(new FakeStatus(), new FakeExecutor(), new FakeProcesses(many), null, TestApps.Catalog);

        var defaultCall = Valid(registry, "list_processes");
        var result = await defaultCall.Tool.Execute(defaultCall.Arguments, default);
        using var json = JsonDocument.Parse(result.Content);
        Assert.Equal(15, json.RootElement.GetProperty("processes").GetArrayLength());
        var memory = json.RootElement.GetProperty("processes").EnumerateArray().Select(p => p.GetProperty("memoryMb").GetInt64()).ToArray();
        Assert.Equal(memory.OrderByDescending(m => m), memory);
        Assert.DoesNotContain("commandLine", result.Content, StringComparison.OrdinalIgnoreCase);
        Assert.True(ToolRegistry.Bound(result).Content.Length <= ToolRegistry.MaxResultCharacters + 20);

        Assert.IsType<ToolValidation.Invalid>(registry.Validate(new ToolCall("1", "list_processes", "{\"limit\":31}")));
        Assert.IsType<ToolValidation.Invalid>(registry.Validate(new ToolCall("1", "list_processes", "{\"limit\":0}")));
        var five = Valid(registry, "list_processes", "{\"limit\":5}");
        using var small = JsonDocument.Parse((await five.Tool.Execute(five.Arguments, default)).Content);
        Assert.Equal(5, small.RootElement.GetProperty("processes").GetArrayLength());
    }

    [Fact]
    public async Task is_process_running_matches_by_normalized_name_and_reports_pids()
    {
        var registry = WindowsTools.CreateRegistry(new FakeStatus(), new FakeExecutor(), new FakeProcesses(new ProcessInfo("Notepad", 111, 1, 1), new ProcessInfo("Notepad", 222, 1, 1), new ProcessInfo("calc", 5, 1, 1)), null, TestApps.Catalog);
        var yes = Valid(registry, "is_process_running", "{\"name\":\"notepad.exe\"}");
        using var found = JsonDocument.Parse((await yes.Tool.Execute(yes.Arguments, default)).Content);
        Assert.True(found.RootElement.GetProperty("running").GetBoolean());
        Assert.Equal(2, found.RootElement.GetProperty("count").GetInt32());
        var no = Valid(registry, "is_process_running", "{\"name\":\"discord\"}");
        using var missing = JsonDocument.Parse((await no.Tool.Execute(no.Arguments, default)).Content);
        Assert.False(missing.RootElement.GetProperty("running").GetBoolean());
        var bad = Valid(registry, "is_process_running", "{\"name\":\"..\\\\evil\"}");
        Assert.False((await bad.Tool.Execute(bad.Arguments, default)).Success);
    }

    [Fact]
    public async Task open_application_hands_the_call_to_the_protected_executor_and_never_starts_windows_code_itself()
    {
        var ops = new FakeProcesses();
        var executor = new FakeExecutor();
        var registry = WindowsTools.CreateRegistry(new FakeStatus(), executor, ops, null, TestApps.Catalog);
        var valid = Valid(registry, "open_application", "{\"name\":\"notepad\"}");
        Assert.Null(await valid.Tool.Precheck!(valid.Arguments, default));
        Assert.Contains("Notepad", valid.Tool.Describe(valid.Arguments));
        var result = await valid.Tool.Execute(valid.Arguments, default);
        Assert.True(result.Success);
        Assert.Equal([("open_application", valid.Arguments.Canonical)], executor.Calls);
        Assert.Empty(ops.Started);
        Assert.Empty(ops.Terminated);
    }

    [Theory]
    [InlineData("1234")]
    [InlineData("C:\\Windows\\notepad.exe")]
    [InlineData("notepad;calc")]
    [InlineData("")]
    public void Process_names_must_be_plain_names_not_pids_or_paths(string raw) => Assert.Null(ProcessNames.Normalize(raw));

    [Fact]
    public void Process_names_are_normalized()
    {
        Assert.Equal("notepad", ProcessNames.Normalize("notepad.exe"));
        Assert.Equal("My App", ProcessNames.Normalize(" My App "));
    }

    private static TerminationCheck Check(string name, int own, params ProcessInfo[] processes) => TerminationGuard.Check(name, processes, own);

    [Fact]
    public void Jarvis_cannot_terminate_itself_or_its_host()
    {
        Assert.Contains("itself", Check("someapp", 50, new ProcessInfo("someapp", 50, 1, 1)).Refusal!.Content);
        Assert.NotNull(Check("dotnet", 1, new ProcessInfo("dotnet", 77, 1, 1)).Refusal);
        Assert.NotNull(Check("Jarvis.Host", 1, new ProcessInfo("Jarvis.Host", 77, 1, 1)).Refusal);
    }

    [Theory]
    [InlineData("lsass")]
    [InlineData("csrss")]
    [InlineData("svchost")]
    [InlineData("winlogon")]
    [InlineData("explorer")]
    [InlineData("System")]
    [InlineData("MsMpEng")]
    public void Protected_system_processes_are_never_terminated(string name)
    {
        var check = Check(name, 1, new ProcessInfo(name, 900, 1, 1));
        Assert.Null(check.Target);
        Assert.Contains("protected", check.Refusal!.Content);
    }

    [Fact]
    public void Session_zero_services_are_never_terminated_even_if_not_listed_as_protected()
    {
        var check = Check("someservice", 1, new ProcessInfo("someservice", 900, 1, 0));
        Assert.Contains("system service", check.Refusal!.Content);
    }

    [Fact]
    public void An_arbitrary_pid_is_not_a_valid_target()
    {
        var check = Check("900", 1, new ProcessInfo("900", 900, 1, 1));
        Assert.Null(check.Target);
        Assert.Contains("not a valid process name", check.Refusal!.Content);
    }

    [Fact]
    public void Several_matches_are_never_terminated_together_and_none_is_reported()
    {
        var many = Check("notepad", 1, new ProcessInfo("notepad", 10, 1, 1), new ProcessInfo("Notepad", 11, 1, 1));
        Assert.Null(many.Target);
        Assert.Contains("2 separate running instances", many.Refusal!.Content);
        Assert.Contains("10", many.Refusal.Content);
        Assert.Contains("not running", Check("ghost", 1).Refusal!.Content);
        var one = Check("notepad", 1, new ProcessInfo("notepad", 10, 1, 1));
        Assert.Null(one.Refusal);
        Assert.Equal(10, one.Target!.Pid);
    }

    [Fact]
    public async Task terminate_process_refuses_unsafe_targets_before_approval_and_never_kills_directly()
    {
        var ops = new FakeProcesses(new ProcessInfo("notepad", 10, 1, 1), new ProcessInfo("twice", 20, 1, 1), new ProcessInfo("twice", 21, 1, 1));
        var executor = new FakeExecutor();
        var registry = WindowsTools.CreateRegistry(new FakeStatus(), executor, ops, ownProcessId: 999, applications: TestApps.Catalog);

        var ambiguous = Valid(registry, "terminate_process", "{\"name\":\"twice\"}");
        Assert.NotNull(await ambiguous.Tool.Precheck!(ambiguous.Arguments, default));

        var good = Valid(registry, "terminate_process", "{\"name\":\"notepad\"}");
        Assert.Null(await good.Tool.Precheck!(good.Arguments, default));
        Assert.True((await good.Tool.Execute(good.Arguments, default)).Success);
        Assert.Equal([("terminate_process", good.Arguments.Canonical)], executor.Calls);
        Assert.Empty(ops.Terminated);
    }

    [Fact]
    public void The_model_cannot_pass_a_pid_to_terminate_process()
    {
        var registry = WindowsTools.CreateRegistry(new FakeStatus(), new FakeExecutor(), new FakeProcesses(), null, TestApps.Catalog);
        Assert.IsType<ToolValidation.Invalid>(registry.Validate(new ToolCall("1", "terminate_process", "{\"pid\":4}")));
        Assert.IsType<ToolValidation.Invalid>(registry.Validate(new ToolCall("1", "terminate_process", "{\"name\":\"a\",\"pid\":4}")));
    }

    [Fact]
    public void Real_process_listing_contains_this_process_and_reads_no_command_lines()
    {
        var all = new SystemProcessOperations().Snapshot();
        Assert.Contains(all, p => p.Pid == Environment.ProcessId);
        Assert.DoesNotContain(typeof(ProcessInfo).GetProperties(), p => p.Name.Contains("Command", StringComparison.OrdinalIgnoreCase));
    }
}

public class ChatTests
{
    private sealed class ScriptedLlm(params string[] answers) : ILlmClient
    {
        private int _next;

        public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default) =>
            Task.FromResult(SelectorStub.IsSelector(messages) ? SelectorStub.Answer : new LlmResponse(answers[Math.Min(_next++, answers.Length - 1)], [], "test/model"));
    }

    private sealed class NoStatus : ISystemStatusProvider
    {
        public SystemStatus Read() => throw new InvalidOperationException("not used");
    }

    [Fact]
    public async Task Chat_without_an_api_key_fails_clearly_without_contacting_anything()
    {
        var error = new StringWriter();
        var code = await ChatCommand.RunAsync(_ => null, _ => throw new InvalidOperationException("no LLM must be created"), new NoStatus(),
            () => throw new InvalidOperationException("no runtime must be created"), new StringReader("hello\n"), new StringWriter(), error);
        Assert.Equal(1, code);
        Assert.Contains("GROQ_API_KEY", error.ToString());
    }

    [Fact]
    public async Task Chat_runs_a_conversation_and_exits_cleanly()
    {
        var output = new StringWriter();
        var code = await ChatCommand.RunAsync(
            n => n == "GROQ_API_KEY" ? "k" : null,
            _ => new ScriptedLlm("Hello owner", "Second answer"),
            new NoStatus(),
            () => new FakeExecutor(),
            new StringReader("hi\n\nمرحبا\nexit\n"),
            output,
            new StringWriter());
        Assert.Equal(0, code);
        var text = output.ToString();
        Assert.Contains("JARVIS v0.1 — Interactive", text);
        Assert.Contains("Type 'exit' to quit.", text);
        Assert.Contains("JARVIS: Hello owner", text);
        Assert.Contains("JARVIS: Second answer", text);
        Assert.Contains("Model: openai/gpt-oss-120b", text);
        Assert.Contains("[model: test/model; tool calls: 0]", text);
        Assert.Contains("Goodbye.", text);
    }

    [Fact]
    public async Task Chat_ends_cleanly_at_end_of_input()
    {
        var output = new StringWriter();
        var code = await ChatCommand.RunAsync(n => n == "GROQ_API_KEY" ? "k" : null, _ => new ScriptedLlm("x"), new NoStatus(), () => new FakeExecutor(), new StringReader(string.Empty), output, new StringWriter());
        Assert.Equal(0, code);
        Assert.Contains("Goodbye.", output.ToString());
    }

    [Theory]
    [InlineData("y", true)]
    [InlineData("Y", true)]
    [InlineData("yes", true)]
    [InlineData("YES", true)]
    [InlineData(" yes ", true)]
    [InlineData("", false)]
    [InlineData("n", false)]
    [InlineData("no", false)]
    [InlineData("yep", false)]
    [InlineData("نعم", false)]
    [InlineData("ok", false)]
    public async Task Only_an_explicit_y_or_yes_approves(string answer, bool expected)
    {
        var output = new StringWriter();
        var gate = new ConsoleApprovalGate(new StringReader(answer + "\n"), output);
        var decision = await gate.RequestAsync(new ApprovalRequest("c1", "open_application", "Open the application 'Notepad'", "name = notepad", "FP"));
        Assert.Equal(expected, decision.Approved);
        Assert.Equal("c1", decision.CallId);
        Assert.Equal("FP", decision.Fingerprint);
        var text = output.ToString();
        Assert.Contains("JARVIS wants to:", text);
        Assert.Contains("Tool:", text);
        Assert.Contains("open_application", text);
        Assert.Contains("Arguments:", text);
        Assert.Contains("Approve? [y/N]", text);
    }

    [Fact]
    public async Task End_of_input_at_the_approval_prompt_denies()
    {
        var gate = new ConsoleApprovalGate(new StringReader(string.Empty), new StringWriter());
        Assert.False((await gate.RequestAsync(new ApprovalRequest("c", "t", "d", "a", "f"))).Approved);
    }
}
