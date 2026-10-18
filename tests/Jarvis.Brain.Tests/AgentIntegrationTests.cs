using System.Text.Json;
using Jarvis.Agents;
using Jarvis.Brain;

namespace Jarvis.Brain.Tests;

public class AgentTaskRoutingTests
{
    private static (string Tool, JsonElement Args)? Route(string utterance)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);
        if (intent is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(intent.ArgumentsJson);
        return (intent.Tool, document.RootElement.Clone());
    }

    [Theory]
    [InlineData("اشتغل على هالمهمة: رتب ملفات التنزيلات وقولي", "start")]
    [InlineData("اشتغل على ترتيب ملفات المشروع وقولي لما تخلص", "start")]
    [InlineData("نفذ المهمة: دور على أكبر الملفات في التنزيلات", "start")]
    [InlineData("work on this task: find the largest files in Downloads", "start")]
    [InlineData("start a task: summarize the project folder", "start")]
    [InlineData("شن المهام اللي شغالة؟", "list")]
    [InlineData("what agent tasks are running?", "list")]
    [InlineData("شن صار في المهمة؟", "status")]
    [InlineData("what is the status of the task", "status")]
    [InlineData("وقف المهمة", "pause")]
    [InlineData("pause the task", "pause")]
    [InlineData("كمل المهمة", "resume")]
    [InlineData("resume the task", "resume")]
    [InlineData("الغي المهمة", "cancel")]
    [InlineData("cancel the task", "cancel")]
    public void The_owners_task_commands_reach_the_hidden_agent_task_tool_without_a_model(string utterance, string action)
    {
        var (tool, args) = Route(utterance)!.Value;

        Assert.Equal(AgentTaskTools.Name, tool);
        Assert.Equal(action, args.GetProperty("action").GetString());
    }

    [Fact]
    public void A_start_command_carries_the_goal_as_written()
    {
        var (_, args) = Route("اشتغل على ترتيب ملفات المشروع وقولي لما تخلص")!.Value;

        Assert.Equal("ترتيب ملفات المشروع وقولي لما تخلص", args.GetProperty("goal").GetString());
        var (_, english) = Route("work on this task: Find the Largest files in Downloads")!.Value;
        Assert.Equal("Find the Largest files in Downloads", english.GetProperty("goal").GetString());
    }

    [Theory]
    [InlineData("وقف مهمة الوكيل 3", "pause", 3)]
    [InlineData("كمل مهمة الوكيل 2", "resume", 2)]
    [InlineData("pause agent task 4", "pause", 4)]
    [InlineData("cancel agent task 2", "cancel", 2)]
    [InlineData("what is the status of agent task 5", "status", 5)]
    public void A_numbered_agent_task_is_always_spelled_as_an_agent_task(string utterance, string action, int reference)
    {
        var (tool, args) = Route(utterance)!.Value;

        Assert.Equal(AgentTaskTools.Name, tool);
        Assert.Equal(action, args.GetProperty("action").GetString());
        Assert.Equal(reference, args.GetProperty("ref").GetInt32());
    }

    [Theory]
    [InlineData("cancel task 2")]
    [InlineData("pause reminder 3")]
    [InlineData("الغي التذكير 2")]
    public void A_numbered_task_or_reminder_still_means_a_schedule(string utterance)
    {
        var routed = Route(utterance);

        Assert.NotNull(routed);
        Assert.StartsWith("schedule_", routed!.Value.Tool, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("اشرح لي ما هي المهام في إدارة المشاريع")]
    [InlineData("tell me about the task manager application")]
    [InlineData("how do I work on my posture")]
    [InlineData("hello")]
    public void Ordinary_sentences_that_only_mention_tasks_are_not_agent_commands(string utterance)
    {
        var routed = Route(utterance);

        Assert.True(routed is null || routed.Value.Tool != AgentTaskTools.Name);
    }

    [Fact]
    public void A_scheduled_command_can_start_or_resume_an_agent_task_because_the_router_understands_it()
    {
        var router = new LocalIntentRouter();

        Assert.Equal(AgentTaskTools.Name, router.TryRoute("كمل مهمة الوكيل 3")!.Tool);
        Assert.Equal(AgentTaskTools.Name, router.TryRoute("اشتغل على ترتيب ملفات المشروع وقولي لما تخلص")!.Tool);
        Assert.Equal(AgentTaskTools.Name, router.TryRoute("resume agent task 3")!.Tool);
    }
}

internal sealed class NoModel : ILlmClient
{
    public int Calls;

    public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        throw new LlmException("no model should be asked", LlmFailureKind.Transient);
    }
}

internal sealed class IdleModel : IAgentModel
{
    public Task<AgentModelReply> CompleteAsync(AgentRequestMode mode, IReadOnlyList<AgentMessage> messages, IReadOnlyList<AgentToolSpec> tools, CancellationToken cancellationToken) =>
        throw new AgentModelUnavailableException("idle");
}

internal sealed class IdleExecutor : IAgentToolExecutor
{
    public Task<AgentToolOutcome> ExecuteAsync(AgentToolRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, "{}"));
}

internal sealed class EmptyCatalog : IAgentCatalog
{
    public IReadOnlyList<AgentFamily> Families { get; } = [];

    public IReadOnlyList<AgentToolSpec> ToolsOf(string familyId) => [];
}

public class AgentTaskToolTests
{
    private sealed class DenyGate : IApprovalGate
    {
        public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, false));
    }

    private static (BrainService Brain, AgentRuntime Runtime, NoModel Model) Rig(out InMemoryAgentRunStore store)
    {
        store = new InMemoryAgentRunStore();
        var runtime = new AgentRuntime(store, new IdleModel(), new IdleExecutor(), new EmptyCatalog(), autoRun: false);
        var registry = new ToolRegistry(AgentTaskTools.CreateAll(() => runtime));
        var model = new NoModel();
        return (new BrainService(model, registry, new DenyGate()) { LocalRouter = new LocalIntentRouter() }, runtime, model);
    }

    [Fact]
    public async Task Starting_a_task_by_voice_text_creates_a_durable_run_with_that_origin_and_never_asks_a_model()
    {
        var (brain, runtime, model) = Rig(out _);

        BrainReply reply;
        using (CommandOrigin.Begin(CommandOrigin.Voice))
        {
            reply = await brain.RespondAsync("اشتغل على ترتيب ملفات المشروع وقولي لما تخلص");
        }

        var run = Assert.Single(runtime.Active());
        Assert.Equal(CommandOrigin.Voice, run.Origin);
        Assert.Equal("ترتيب ملفات المشروع وقولي لما تخلص", run.Goal);
        Assert.Equal("local", reply.Route);
        Assert.Contains("1", reply.Text);
        Assert.Equal(0, model.Calls);
    }

    [Theory]
    [InlineData("telegram")]
    [InlineData("desktop")]
    [InlineData("scheduled")]
    public async Task The_origin_of_the_command_is_the_origin_of_the_run(string origin)
    {
        var (brain, runtime, _) = Rig(out _);

        using (CommandOrigin.Begin(origin))
        {
            await brain.RespondAsync("work on this task: summarize the project folder");
        }

        Assert.Equal(origin, Assert.Single(runtime.Active()).Origin);
    }

    [Fact]
    public async Task With_one_active_task_the_bare_commands_operate_on_it_and_with_several_the_owner_is_asked_which()
    {
        var (brain, runtime, _) = Rig(out _);
        await brain.RespondAsync("work on this task: first thing to do please");

        var paused = await brain.RespondAsync("pause the task");
        Assert.Contains("Paused task 1", paused.Text);
        Assert.Equal(RunStatus.Paused, runtime.ByRef(1)!.Status);
        Assert.Contains("Resumed task 1", (await brain.RespondAsync("resume the task")).Text);

        await brain.RespondAsync("work on this task: second thing to do please");
        var ambiguous = await brain.RespondAsync("cancel the task");

        Assert.Contains("Which task?", ambiguous.Text);
        Assert.Contains("#1", ambiguous.Text);
        Assert.Contains("#2", ambiguous.Text);
        Assert.Equal(2, runtime.Active().Count);

        var named = await brain.RespondAsync("cancel agent task 2");
        Assert.Contains("Cancelled task 2", named.Text);
        Assert.Equal(RunStatus.Cancelled, runtime.ByRef(2)!.Status);
        Assert.NotEqual(RunStatus.Cancelled, runtime.ByRef(1)!.Status);
    }

    [Fact]
    public async Task The_same_request_twice_is_one_task_and_the_list_and_status_are_answered_locally()
    {
        var (brain, runtime, model) = Rig(out _);

        await brain.RespondAsync("work on this task: summarize the project folder");
        var again = await brain.RespondAsync("work on this task: summarize the project folder");
        var list = await brain.RespondAsync("what agent tasks are running?");
        var status = await brain.RespondAsync("what is the status of the task");

        Assert.Single(runtime.Active());
        Assert.Contains("already running", again.Text);
        Assert.Contains("#1", list.Text);
        Assert.Contains("#1", status.Text);
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task Arabic_commands_get_arabic_answers()
    {
        var (brain, _, _) = Rig(out _);

        var started = await brain.RespondAsync("اشتغل على هالمهمة: رتب ملفات التنزيلات وقولي");
        var listed = await brain.RespondAsync("شن المهام اللي شغالة؟");

        Assert.Contains("بدأت المهمة", started.Text);
        Assert.Contains("#1", listed.Text);
    }

    [Fact]
    public async Task Answering_a_waiting_task_continues_that_same_run()
    {
        var (brain, runtime, _) = Rig(out var store);
        await brain.RespondAsync("work on this task: summarize the project folder");
        var run = runtime.Active()[0];
        await runtime.DriveAsync(run.Id, CancellationToken.None); // the idle model makes it pause
        Assert.Equal(RunStatus.Paused, runtime.Get(run.Id)!.Status);
        var stored = store.Get(run.Id)!;
        stored.Status = RunStatus.WaitingInput;
        stored.Question = "Which folder?";
        Assert.True(store.Update(stored, stored.Version));

        var reply = await brain.RespondAsync("answer the task: Downloads");

        Assert.Contains("continuing task 1", reply.Text);
        Assert.Equal(RunStatus.Running, runtime.Get(run.Id)!.Status);
        Assert.Contains("Downloads", runtime.Get(run.Id)!.Notes);
    }

    [Fact]
    public void The_task_tool_is_hidden_from_the_model_and_read_commands_need_no_approval()
    {
        var runtime = new AgentRuntime(new InMemoryAgentRunStore(), new IdleModel(), new IdleExecutor(), new EmptyCatalog(), autoRun: false);
        var registry = new ToolRegistry(AgentTaskTools.CreateAll(() => runtime));

        Assert.Empty(registry.LlmDefinitions);
        var valid = Assert.IsType<ToolValidation.Valid>(registry.Validate(new ToolCall("1", AgentTaskTools.Name, "{\"action\":\"list\"}")));
        Assert.Equal(ToolSafety.ReadOnlySafe, valid.Tool.SafetyOf(valid.Arguments));
        var start = Assert.IsType<ToolValidation.Valid>(registry.Validate(new ToolCall("2", AgentTaskTools.Name, "{\"action\":\"start\",\"goal\":\"a goal\"}")));
        Assert.Equal(ToolSafety.LowRiskAction, start.Tool.SafetyOf(start.Arguments));
    }
}

public class AgentCatalogAndExecutorTests
{
    private static ToolDefinition Tool(string name, ToolSafety safety, Func<ToolArguments, Task<ToolResult>>? run = null, bool hidden = false) =>
        new(name, name + " tool.", [], safety, (args, _) => run is null ? Task.FromResult(ToolResult.Ok(new { ok = true })) : run(args), _ => name) { HiddenFromModel = hidden };

    private static ToolRegistry Registry(Func<ToolArguments, Task<ToolResult>>? delete = null) => new(
    [
        Tool("fs_list", ToolSafety.ReadOnlySafe),
        Tool("fs_delete", ToolSafety.ReversibleAction, delete),
        Tool("browser_page", ToolSafety.ReadOnlySafe),
        Tool("schedule_create", ToolSafety.ReversibleAction, hidden: true),
        Tool("schedule_list", ToolSafety.ReadOnlySafe, hidden: true),
        Tool("agent_do", ToolSafety.LowRiskAction, hidden: true),
        Tool("memory_search", ToolSafety.ReadOnlySafe),
        Tool("memory_list", ToolSafety.ReadOnlySafe),
        Tool("memory_save", ToolSafety.ReversibleAction),
        Tool("memory_forget", ToolSafety.ReversibleAction),
    ]);

    [Fact]
    public void Agent_only_capabilities_are_in_the_agent_catalog_but_never_in_ordinary_chat()
    {
        var registry = Registry();
        var catalog = new BrainAgentCatalog(registry);

        Assert.Contains(catalog.Families, f => f.Id == "scheduling");
        Assert.Contains(catalog.Families, f => f.Id == "personal_agent");
        Assert.Contains(catalog.Families, f => f.Id == "memory_read");
        Assert.Contains("schedule_create", catalog.ToolsOf("scheduling").Select(t => t.Name));
        Assert.Equal(["agent_do"], catalog.ToolsOf("personal_agent").Select(t => t.Name));

        // Chat still cannot see the hidden ones.
        Assert.DoesNotContain(registry.LlmDefinitions, d => d.Name is "schedule_create" or "schedule_list" or "agent_do");
    }

    [Fact]
    public void Memory_is_read_only_for_an_agent_run()
    {
        var catalog = new BrainAgentCatalog(Registry());

        Assert.DoesNotContain(catalog.Families, f => f.Id == "memory");
        Assert.Equal(["memory_search", "memory_list"], catalog.ToolsOf("memory_read").Select(t => t.Name));
        Assert.False(catalog.Contains("memory_save"));
        Assert.False(catalog.Contains("memory_forget"));
        Assert.False(catalog.Contains("powershell_run"));
    }

    [Fact]
    public void Every_agent_family_stays_within_the_schema_budget()
    {
        var catalog = new BrainAgentCatalog(Registry());

        Assert.All(catalog.Families, f => Assert.True(
            catalog.ToolsOf(f.Id).Sum(t => t.Name.Length + t.Description.Length + t.SchemaJson.Length) <= ToolFamilies.SchemaBudgetCharacters, f.Id));
    }

    private sealed class RecordingGate(Func<bool> approve, List<string> log) : IApprovalGate
    {
        public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            log.Add("gate");
            return Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, approve()));
        }
    }

    private static AgentToolRequest Request(string tool, AgentCallHooks hooks) =>
        new("run1", 1, "step-123456", 1, "desktop", "do it", new AgentToolCall("call-1", tool, "{}"), hooks);

    [Fact]
    public async Task A_read_only_call_runs_through_the_normal_pipeline_without_asking()
    {
        var log = new List<string>();
        var registry = Registry();
        var brain = new BrainService(new NoModel(), registry, new RecordingGate(() => true, log));
        var executor = new BrainAgentExecutor(brain, new BrainAgentCatalog(registry));

        var outcome = await executor.ExecuteAsync(Request("fs_list", new AgentCallHooks()), CancellationToken.None);

        Assert.Equal(AgentDisposition.Succeeded, outcome.Disposition);
        Assert.Empty(log);
    }

    [Fact]
    public async Task A_protected_call_tells_the_agent_before_the_owner_is_asked_and_the_hook_sees_the_answer()
    {
        var log = new List<string>();
        var executed = 0;
        var registry = Registry(_ =>
        {
            executed++;
            log.Add("executed");
            return Task.FromResult(ToolResult.Ok(new { deleted = 1 }));
        });
        var brain = new BrainService(new NoModel(), registry, new RecordingGate(() => true, log));
        var executor = new BrainAgentExecutor(brain, new BrainAgentCatalog(registry));
        var hooks = new AgentCallHooks
        {
            ApprovalRequested = _ =>
            {
                log.Add("saved-waiting");
                return Task.CompletedTask;
            },
            ApprovalResolved = approved =>
            {
                log.Add("resolved:" + approved);
                return Task.CompletedTask;
            },
            Invoking = _ => log.Add("invoking"),
        };

        var outcome = await executor.ExecuteAsync(Request("fs_delete", hooks), CancellationToken.None);

        Assert.Equal(AgentDisposition.Succeeded, outcome.Disposition);
        Assert.Equal(1, executed);
        Assert.Equal(["saved-waiting", "gate", "resolved:True", "invoking", "executed"], log);
    }

    [Fact]
    public async Task A_large_structured_result_reaches_the_agent_whole_not_cut_at_the_chat_limit()
    {
        var big = "{\"total\":61,\"shown\":61,\"more\":false,\"entries\":[" + string.Join(",", Enumerable.Range(1, 61).Select(i => "{\"id\":\"f-" + i + "\",\"name\":\"installer-" + i + ".exe\",\"folder\":false,\"kind\":\"program\",\"size\":\"" + (300 - i) + " MB\",\"modified\":\"2026-08-11 13:26\",\"location\":\"C:\\\\Users\\\\owner\\\\Downloads\"}")) + "]}";
        Assert.True(big.Length > ToolRegistry.MaxResultCharacters);
        var registry = new ToolRegistry([Tool("fs_list", ToolSafety.ReadOnlySafe, _ => Task.FromResult(new ToolResult(true, big)))]);
        var brain = new BrainService(new NoModel(), registry, new RecordingGate(() => true, []));
        var executor = new BrainAgentExecutor(brain, new BrainAgentCatalog(registry));

        var outcome = await executor.ExecuteAsync(Request("fs_list", new AgentCallHooks()), CancellationToken.None);

        Assert.Equal(big, outcome.Content);
        Assert.False(outcome.Truncated);
        using var document = JsonDocument.Parse(outcome.Content);
        Assert.Equal(61, document.RootElement.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task Only_a_runaway_result_is_cut_and_then_it_is_reported_as_cut()
    {
        var runaway = new string('x', BrainAgentExecutor.MaxResultCharacters + 10);
        var registry = new ToolRegistry([Tool("fs_list", ToolSafety.ReadOnlySafe, _ => Task.FromResult(new ToolResult(true, runaway)))]);
        var brain = new BrainService(new NoModel(), registry, new RecordingGate(() => true, []));
        var executor = new BrainAgentExecutor(brain, new BrainAgentCatalog(registry));

        var outcome = await executor.ExecuteAsync(Request("fs_list", new AgentCallHooks()), CancellationToken.None);

        Assert.True(outcome.Truncated);
        Assert.Equal(BrainAgentExecutor.MaxResultCharacters, outcome.Content.Length);
    }

    [Fact]
    public async Task The_chat_path_still_bounds_a_tool_result_for_the_model()
    {
        var big = new string('y', ToolRegistry.MaxResultCharacters + 500);
        var registry = new ToolRegistry([Tool("fs_list", ToolSafety.ReadOnlySafe, _ => Task.FromResult(new ToolResult(true, big)))]);

        Assert.Equal(ToolRegistry.MaxResultCharacters + "...[truncated]".Length, ToolRegistry.Bound(new ToolResult(true, big)).Content.Length);
        Assert.NotNull(registry.DefinitionOf("fs_list"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_denied_call_is_not_executed_and_is_reported_as_a_policy_denial()
    {
        var executed = 0;
        var registry = Registry(_ =>
        {
            executed++;
            return Task.FromResult(ToolResult.Ok(new { deleted = 1 }));
        });
        var brain = new BrainService(new NoModel(), registry, new RecordingGate(() => false, []));
        var executor = new BrainAgentExecutor(brain, new BrainAgentCatalog(registry));

        var outcome = await executor.ExecuteAsync(Request("fs_delete", new AgentCallHooks()), CancellationToken.None);

        Assert.Equal(AgentDisposition.PolicyDenied, outcome.Disposition);
        Assert.Equal(0, executed);
    }

    [Fact]
    public async Task A_tool_outside_the_agent_catalog_is_refused_before_anything_runs()
    {
        var executed = 0;
        var registry = new ToolRegistry([Tool("memory_save", ToolSafety.ReversibleAction, _ =>
        {
            executed++;
            return Task.FromResult(ToolResult.Ok(new { saved = true }));
        })]);
        var brain = new BrainService(new NoModel(), registry, new RecordingGate(() => true, []));
        var executor = new BrainAgentExecutor(brain, new BrainAgentCatalog(registry));

        var outcome = await executor.ExecuteAsync(Request("memory_save", new AgentCallHooks()), CancellationToken.None);

        Assert.Equal(AgentDisposition.KnownFailure, outcome.Disposition);
        Assert.Equal(0, executed);
    }

    [Fact]
    public async Task A_tool_that_fails_after_it_may_have_changed_something_is_an_unknown_outcome()
    {
        var registry = Registry(_ => throw new InvalidOperationException("boom"));
        var brain = new BrainService(new NoModel(), registry, new RecordingGate(() => true, []));
        var executor = new BrainAgentExecutor(brain, new BrainAgentCatalog(registry));

        var outcome = await executor.ExecuteAsync(Request("fs_delete", new AgentCallHooks()), CancellationToken.None);

        Assert.Equal(AgentDisposition.UnknownOutcome, outcome.Disposition);
        Assert.DoesNotContain("boom", outcome.Content);
    }

    private sealed class FixedModel(Func<LlmResponse> answer) : ILlmClient
    {
        public IReadOnlyList<LlmToolDefinition>? Tools;

        public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
        {
            Tools = tools;
            return Task.FromResult(answer());
        }
    }

    [Fact]
    public async Task The_agent_model_port_maps_calls_and_never_leaks_a_provider_failure()
    {
        var model = new BrainAgentModel(new FixedModel(() => new LlmResponse("text", [new ToolCall("c1", "fs_list", "{}")], "groq/x")));
        var reply = await model.CompleteAsync(AgentRequestMode.ToolSelect, [new AgentMessage("system", "s"), new AgentMessage("user", "u")], [new AgentToolSpec("fs_list", "d", "{}")], CancellationToken.None);

        Assert.Equal(new AgentToolCall("c1", "fs_list", "{}"), Assert.Single(reply.Calls));
        Assert.Equal("groq/x", reply.Model);

        var failing = new BrainAgentModel(new FixedModel(() => throw new LlmException("SECRET provider text sk-123", LlmFailureKind.Transient) { Category = LlmFailureCategory.RateLimited }));
        var failure = await Assert.ThrowsAsync<AgentModelUnavailableException>(() =>
            failing.CompleteAsync(AgentRequestMode.Plan, [new AgentMessage("user", "u")], [], CancellationToken.None));
        Assert.DoesNotContain("SECRET", failure.Message);
    }

    [Fact]
    public async Task A_planned_run_never_sends_more_than_the_family_tools_to_the_model()
    {
        var registry = Registry();
        var catalog = new BrainAgentCatalog(registry);
        var model = new FixedModel(() => new LlmResponse(null, [new ToolCall("c1", "fs_list", "{}")], "m"));
        var port = new BrainAgentModel(model);

        await port.CompleteAsync(AgentRequestMode.ToolSelect, [new AgentMessage("user", "u")], catalog.ToolsOf("files"), CancellationToken.None);

        Assert.All(model.Tools!, t => Assert.True(ToolFamilies.All.First(f => f.Id == "files").Owns(t.Name)));
        Assert.True(ToolFamilies.SchemaCharacters(model.Tools!) <= ToolFamilies.SchemaBudgetCharacters);
    }
}
