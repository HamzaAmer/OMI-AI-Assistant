using System.Text.Json;
using Jarvis.Agents;
using Jarvis.Brain;
using Jarvis.Infrastructure.Agents;
using Jarvis.Infrastructure.Runtime;

namespace Jarvis.Infrastructure.Tests;

internal sealed class TempDatabase : IDisposable
{
    private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jarvis-agents-" + Guid.NewGuid().ToString("N"));

    public TempDatabase() => Directory.CreateDirectory(_directory);

    public string DatabasePath => System.IO.Path.Combine(_directory, "runtime.db");

    /// <summary>A fresh connection to the same file, like a restarted process.</summary>
    public SqliteAgentRunStore OpenStore() => new(new SqliteDatabase(DatabasePath));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public class SqliteAgentRunStoreTests
{
    private static AgentRun NewRun(IAgentRunStore store, string goal = "goal", string? key = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Ref = store.NextRef(),
        Goal = goal,
        Origin = "desktop",
        IdempotencyKey = key,
        CreatedUtc = DateTimeOffset.UtcNow,
        UpdatedUtc = DateTimeOffset.UtcNow,
        Steps =
        [
            new AgentStep { Id = "a" + Guid.NewGuid().ToString("N"), Sequence = 1, Description = "first", Family = "files", Call = new AgentToolCall("c1", "fs_search", "{\"q\":1}") },
            new AgentStep { Id = "b" + Guid.NewGuid().ToString("N"), Sequence = 2, Description = "second" },
        ],
    };

    [Fact]
    public void A_run_and_its_steps_round_trip_through_the_database_and_a_restart()
    {
        using var db = new TempDatabase();
        var store = db.OpenStore();
        var run = NewRun(store);
        run.Notes.Add("owner note");
        run.Steps[0].Status = StepStatus.Succeeded;
        run.Steps[0].Observation = "found 3";
        Assert.True(store.Insert(run));

        var loaded = db.OpenStore().Get(run.Id)!;

        Assert.Equal(run.Goal, loaded.Goal);
        Assert.Equal(["owner note"], loaded.Notes);
        Assert.Equal(["first", "second"], loaded.Steps.Select(s => s.Description));
        Assert.Equal(StepStatus.Succeeded, loaded.Steps[0].Status);
        Assert.Equal("found 3", loaded.Steps[0].Observation);
        Assert.Equal(new AgentToolCall("c1", "fs_search", "{\"q\":1}"), loaded.Steps[0].Call);
        Assert.Equal(run.Id, db.OpenStore().ByRef(run.Ref)!.Id);
    }

    [Fact]
    public void An_observations_completeness_and_counts_survive_a_restart()
    {
        using var db = new TempDatabase();
        var store = db.OpenStore();
        var run = NewRun(store);
        var step = run.Steps[0];
        step.Status = StepStatus.Succeeded;
        step.Observation = "[PARTIAL: showing 25 of 61 entries, ordered by size_desc; 36 not shown. Do not claim these are all the results.]\n1. a | 231 MB";
        step.ObservationCompleteness = ObservationCompleteness.Partial;
        step.ObservationShown = 25;
        step.ObservationTotal = 61;
        step.ObservationOmitted = 36;
        step.ObservationOrderedBy = "size_desc";
        run.Result = new AgentRunResult { Succeeded = true, Summary = "based on the entries shown", BasedOnPartialData = true };
        Assert.True(store.Insert(run));

        var loaded = db.OpenStore().Get(run.Id)!;

        var restored = loaded.Steps[0];
        Assert.Equal(ObservationCompleteness.Partial, restored.ObservationCompleteness);
        Assert.Equal((25, 61, 36, "size_desc"), (restored.ObservationShown, restored.ObservationTotal, restored.ObservationOmitted, restored.ObservationOrderedBy));
        Assert.Equal(step.Observation, restored.Observation);
        Assert.True(loaded.Result!.BasedOnPartialData);
    }

    [Fact]
    public void Updates_are_compare_and_set_on_the_version()
    {
        using var db = new TempDatabase();
        var store = db.OpenStore();
        var run = NewRun(store);
        Assert.True(store.Insert(run));
        var first = store.Get(run.Id)!;
        var second = store.Get(run.Id)!;

        first.Status = RunStatus.Running;
        Assert.True(store.Update(first, first.Version));
        second.Status = RunStatus.Paused;
        Assert.False(store.Update(second, second.Version));

        var current = store.Get(run.Id)!;
        Assert.Equal(RunStatus.Running, current.Status);
        Assert.Equal(1, current.Version);
        Assert.Equal(first.Version, current.Version);
    }

    [Fact]
    public void An_idempotency_key_is_unique_and_references_never_repeat()
    {
        using var db = new TempDatabase();
        var store = db.OpenStore();
        var one = NewRun(store, key: "tg:1");
        var two = NewRun(store, key: "tg:1");

        Assert.True(store.Insert(one));
        Assert.False(store.Insert(two));
        Assert.Equal(one.Id, store.FindByKey("tg:1")!.Id);

        var refs = Enumerable.Range(0, 40).AsParallel().Select(_ => store.NextRef()).ToList();
        Assert.Equal(refs.Count, refs.Distinct().Count());
    }

    [Fact]
    public void Lists_are_bounded_newest_first_and_can_be_limited_to_active_runs()
    {
        using var db = new TempDatabase();
        var store = db.OpenStore();
        var runs = Enumerable.Range(0, 5).Select(i => NewRun(store, "goal " + i)).ToList();
        for (var i = 0; i < runs.Count; i++)
        {
            runs[i].UpdatedUtc = DateTimeOffset.UtcNow.AddMinutes(i);
            Assert.True(store.Insert(runs[i]));
        }

        var finished = store.Get(runs[0].Id)!;
        finished.Status = RunStatus.Completed;
        Assert.True(store.Update(finished, finished.Version));

        Assert.Equal(["goal 4", "goal 3", "goal 2"], store.List(activeOnly: true, 3).Select(r => r.Goal));
        Assert.Equal(5, store.List(activeOnly: false).Count);
        Assert.Equal(4, store.List(activeOnly: true).Count);
    }

    [Fact]
    public void Events_are_compact_ordered_and_bounded_per_run()
    {
        using var db = new TempDatabase();
        var store = db.OpenStore();
        var run = NewRun(store);
        Assert.True(store.Insert(run));
        for (var i = 0; i < 260; i++)
        {
            store.AddEvent(run.Id, null, DateTimeOffset.UtcNow, AgentEventKind.StepSucceeded, "e" + i);
        }

        var events = store.Events(run.Id, 500);

        Assert.True(events.Count <= 200);
        Assert.Equal("e259", events[^1].Data);
        Assert.Equal(events.Select(e => e.Sequence).Order(), events.Select(e => e.Sequence));
    }

    [Fact]
    public void The_database_holds_no_prompt_or_provider_payload_columns()
    {
        using var db = new TempDatabase();
        var store = db.OpenStore();
        var run = NewRun(store);
        Assert.True(store.Insert(run));

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db.DatabasePath + ";Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(name) FROM pragma_table_info('agent_runs') UNION ALL SELECT group_concat(name) FROM pragma_table_info('agent_steps') UNION ALL SELECT group_concat(name) FROM pragma_table_info('agent_events')";
        var columns = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                columns.Add(reader.GetString(0));
            }
        }

        Assert.Equal(3, columns.Count);
        Assert.DoesNotContain(columns, c => c.Contains("prompt", StringComparison.OrdinalIgnoreCase) || c.Contains("transcript", StringComparison.OrdinalIgnoreCase) || c.Contains("payload", StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed class ScriptedAgentModel(Func<AgentRequestMode, IReadOnlyList<AgentToolSpec>, int, AgentModelReply> answer) : IAgentModel
{
    private int _toolSelects;

    public readonly List<(AgentRequestMode Mode, int Tools)> Seen = [];

    /// <summary>When set, the model's second tool-selection never returns: the process "stops" there.</summary>
    public TaskCompletionSource? StopAtSecondToolSelect { get; set; }

    public async Task<AgentModelReply> CompleteAsync(AgentRequestMode mode, IReadOnlyList<AgentMessage> messages, IReadOnlyList<AgentToolSpec> tools, CancellationToken cancellationToken)
    {
        Seen.Add((mode, tools.Count));
        if (mode == AgentRequestMode.ToolSelect && ++_toolSelects == 2 && StopAtSecondToolSelect is { } stop)
        {
            stop.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return answer(mode, tools, _toolSelects);
    }
}

public class AgentWorkflowTests
{
    private sealed class DenyAll : IApprovalGate
    {
        public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, false));
    }

    private sealed class NoLlm : ILlmClient
    {
        public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default) =>
            throw new LlmException("not used", LlmFailureKind.Transient);
    }

    private sealed class ScriptedExecutor(Func<AgentToolRequest, AgentToolOutcome> run) : IAgentToolExecutor
    {
        public Task<AgentToolOutcome> ExecuteAsync(AgentToolRequest request, CancellationToken cancellationToken) => Task.FromResult(run(request));
    }

    private static ToolDefinition ReadTool(string name, Func<string> result, List<string> calls) => new(
        name, name + ".", [new ToolParameter("path", "A folder.", ToolParameterKind.String, false, 100), new ToolParameter("limit", "How many.", ToolParameterKind.Integer, false, 0, 1, 100)],
        ToolSafety.ReadOnlySafe, (args, _) =>
        {
            calls.Add(name + ":" + args.GetString("path"));
            return Task.FromResult(new ToolResult(true, result()));
        }, _ => name);

    private static string PlanJson(params (string Description, string Family)[] steps) =>
        JsonSerializer.Serialize(new { objective = "find the largest files", completion_criteria = "a ranked list", steps = steps.Select(s => new { description = s.Description, family = s.Family }) });

    [Fact]
    public async Task The_read_only_largest_files_workflow_plans_runs_bounded_tools_observes_and_finishes_without_mutation_and_survives_a_restart_between_steps()
    {
        using var db = new TempDatabase();
        var calls = new List<string>();
        var huge = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 5000).Select(i => "{\"name\":\"file" + i + ".iso\",\"size\":" + (5000 - i) + "}")) + "]}";
        var registry = new ToolRegistry(
        [
            ReadTool("fs_search", () => huge, calls),
            ReadTool("fs_info", () => "{\"size\":1234,\"kind\":\"iso\"}", calls),
        ]);
        var brain = new BrainService(new NoLlm(), registry, new DenyAll());
        var catalog = new BrainAgentCatalog(registry);
        var model = new ScriptedAgentModel((mode, tools, selects) => mode switch
        {
            AgentRequestMode.Plan => new AgentModelReply(PlanJson(("list the largest files in Downloads", "files"), ("inspect the biggest one", "files"), ("decide what is worth reviewing", "none")), []),
            AgentRequestMode.ToolSelect when selects == 1 => new AgentModelReply(null, [new AgentToolCall("c1", "fs_search", "{\"path\":\"Downloads\",\"limit\":10}")]),
            AgentRequestMode.ToolSelect => new AgentModelReply(null, [new AgentToolCall("c2", "fs_info", "{\"path\":\"Downloads\"}")]),
            AgentRequestMode.SummarizeObservation => new AgentModelReply("The biggest installers are worth a look.", []),
            _ => new AgentModelReply("Reviewed the Downloads folder: the largest files are installers worth reviewing.", []),
        })
        {
            StopAtSecondToolSelect = new TaskCompletionSource(),
        };

        // First process: step 1 completes, then the process stops while step 2 is being prepared.
        var first = new AgentRuntime(db.OpenStore(), model, new BrainAgentExecutor(brain, catalog), catalog, autoRun: false);
        var started = first.Start("Find the largest files in Downloads and summarize what is worth reviewing. Do not delete or move anything.", "desktop");
        using var stop = new CancellationTokenSource();
        var drive = first.DriveAsync(started.Run!.Id, stop.Token);
        await model.StopAtSecondToolSelect.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await drive;
        Assert.Equal(RunStatus.Running, db.OpenStore().Get(started.Run.Id)!.Status);
        model.StopAtSecondToolSelect = null;

        // Second process: the same database, the same run; it picks up and finishes.
        var second = new AgentRuntime(db.OpenStore(), model, new BrainAgentExecutor(brain, catalog), catalog, autoRun: false);
        second.Recover();
        await second.DriveAsync(started.Run.Id, CancellationToken.None);

        var run = second.Get(started.Run.Id)!;
        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.True(run.Result!.Succeeded);
        Assert.Contains("installers", run.Result.Summary);
        Assert.Equal(3, run.Steps.Count(s => s.Status == StepStatus.Succeeded));
        // The huge listing never reached the model in full.
        Assert.All(run.Steps, s => Assert.True((s.Observation ?? string.Empty).Length <= second.Limits.MaxObservationChars));
        Assert.Contains("not shown", run.Steps[0].Observation); // the entries left out are counted, not silently dropped
        Assert.Equal(ObservationCompleteness.Partial, run.Steps[0].ObservationCompleteness);
        Assert.Equal(5000, run.Steps[0].ObservationShown + run.Steps[0].ObservationOmitted);
        // Only read-only tools ran, and the finished step was not repeated after the restart.
        Assert.Equal(["fs_search:Downloads", "fs_info:Downloads"], calls);
        // Every model request carried only its own family's tools (or none), never the whole registry.
        Assert.All(model.Seen, s => Assert.True(s.Tools <= 2));
    }

    [Fact]
    public async Task Waiting_input_paused_completed_and_waiting_approval_runs_survive_a_database_restart_unchanged()
    {
        using var db = new TempDatabase();
        var store = db.OpenStore();
        AgentRun Seed(string goal, RunStatus status, Action<AgentRun>? tweak = null)
        {
            var run = new AgentRun
            {
                Id = Guid.NewGuid().ToString("N"),
                Ref = store.NextRef(),
                Goal = goal,
                Origin = "telegram",
                CreatedUtc = DateTimeOffset.UtcNow,
                UpdatedUtc = DateTimeOffset.UtcNow,
                Status = status,
                NeedsPlan = false,
                PlanGeneration = 1,
                Steps = [new AgentStep { Id = "s" + Guid.NewGuid().ToString("N"), Sequence = 1, Description = "step", Family = "files", Status = StepStatus.Ready, Call = new AgentToolCall("c", "fs_search", "{}") }],
            };
            tweak?.Invoke(run);
            Assert.True(store.Insert(run));
            return run;
        }

        var input = Seed("waits for input", RunStatus.WaitingInput, r => r.Question = "Which folder?");
        var paused = Seed("is paused", RunStatus.Paused, r => r.PausedFrom = RunStatus.Running);
        var done = Seed("is done", RunStatus.Completed, r => r.Result = new AgentRunResult { Succeeded = true, Summary = "ok" });
        var approval = Seed("waits for approval", RunStatus.WaitingApproval, r => r.Steps[0].Status = StepStatus.WaitingApproval);

        var executed = new List<AgentToolCall>();
        var executor = new ScriptedExecutor(request =>
        {
            executed.Add(request.Call);
            return new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"ok\":true}");
        });
        var restarted = new AgentRuntime(
            db.OpenStore(), new ScriptedAgentModel((mode, _, _) => new AgentModelReply(mode == AgentRequestMode.Finalize ? "done" : null, [])),
            executor, new BrainAgentCatalog(new ToolRegistry([])), autoRun: false);

        restarted.Recover();

        Assert.Equal(RunStatus.WaitingInput, restarted.Get(input.Id)!.Status);
        Assert.Equal("Which folder?", restarted.Get(input.Id)!.Question);
        Assert.Equal(RunStatus.Paused, restarted.Get(paused.Id)!.Status);
        Assert.Equal(RunStatus.Completed, restarted.Get(done.Id)!.Status);
        Assert.Equal(RunStatus.Running, restarted.Get(approval.Id)!.Status);
        Assert.Empty(executed);
        foreach (var id in new[] { input.Id, paused.Id, done.Id })
        {
            await restarted.DriveAsync(id, CancellationToken.None);
        }

        Assert.Empty(executed);
        Assert.Equal(RunStatus.WaitingInput, restarted.Get(input.Id)!.Status);
        Assert.Equal(RunStatus.Paused, restarted.Get(paused.Id)!.Status);

        // The run that was waiting for approval asks again, for exactly the call it had.
        await restarted.DriveAsync(approval.Id, CancellationToken.None);
        Assert.Equal(new AgentToolCall("c", "fs_search", "{}"), Assert.Single(executed));
        Assert.Equal(RunStatus.Completed, restarted.Get(approval.Id)!.Status);
    }
}
