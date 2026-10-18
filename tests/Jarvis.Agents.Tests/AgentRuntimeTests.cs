using System.Text.Json;

namespace Jarvis.Agents.Tests;

internal sealed class FakeCatalog : IAgentCatalog
{
    private static readonly AgentToolSpec[] Files = [new("fs_search", "Search files.", "{}"), new("fs_info", "File info.", "{}"), new("fs_delete", "Delete.", "{}")];
    private static readonly AgentToolSpec[] Browser = [new("browser_page", "Read page.", "{}")];
    private static readonly AgentToolSpec[] Scheduling = [new("schedule_create", "Create a reminder.", "{}")];
    private static readonly AgentToolSpec[] Personal = [new("agent_do", "Personal agent action.", "{}")];

    public IReadOnlyList<AgentFamily> Families { get; } =
    [
        new("files", "files"), new("browser", "web pages"), new("scheduling", "reminders (agent only)"), new("personal_agent", "projects and goals (agent only)"),
    ];

    public IReadOnlyList<AgentToolSpec> ToolsOf(string familyId) => familyId switch
    {
        "files" => Files,
        "browser" => Browser,
        "scheduling" => Scheduling,
        "personal_agent" => Personal,
        _ => [],
    };
}

internal sealed class ScriptModel : IAgentModel
{
    public readonly List<AgentRequestMode> Modes = [];
    public readonly List<IReadOnlyList<AgentToolSpec>> ToolsSeen = [];
    public Func<AgentRequestMode, IReadOnlyList<AgentMessage>, IReadOnlyList<AgentToolSpec>, int, AgentModelReply> Behavior { get; set; } = Default;

    public int Calls => Modes.Count;

    public static string PlanJson(params (string Description, string? Family)[] steps) => JsonSerializer.Serialize(new
    {
        objective = "objective",
        completion_criteria = "criteria",
        assumptions = new[] { "assumption" },
        steps = steps.Select(s => new { description = s.Description, family = s.Family ?? "none" }),
    });

    public static AgentModelReply Default(AgentRequestMode mode, IReadOnlyList<AgentMessage> messages, IReadOnlyList<AgentToolSpec> tools, int call) => mode switch
    {
        AgentRequestMode.Plan or AgentRequestMode.Replan => new AgentModelReply(PlanJson(("list the files", "files"), ("inspect the largest", "files")), []),
        AgentRequestMode.ToolSelect => new AgentModelReply(null, [new AgentToolCall("c" + call, tools[0].Name, "{\"n\":" + call + "}")]),
        AgentRequestMode.Finalize => new AgentModelReply("All done.", []),
        _ => new AgentModelReply("noted", []),
    };

    public Task<AgentModelReply> CompleteAsync(AgentRequestMode mode, IReadOnlyList<AgentMessage> messages, IReadOnlyList<AgentToolSpec> tools, CancellationToken cancellationToken)
    {
        Modes.Add(mode);
        ToolsSeen.Add(tools);
        return Task.FromResult(Behavior(mode, messages, tools, Modes.Count));
    }
}

internal sealed class ScriptExecutor : IAgentToolExecutor
{
    public readonly List<AgentToolRequest> Requests = [];
    private int _inFlight;
    public int MaxInFlight;
    public Func<AgentToolRequest, Task<AgentToolOutcome>> Behavior { get; set; } = _ => Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"ok\":true}"));

    public async Task<AgentToolOutcome> ExecuteAsync(AgentToolRequest request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            Requests.Add(request);
        }

        var now = Interlocked.Increment(ref _inFlight);
        lock (this)
        {
            MaxInFlight = Math.Max(MaxInFlight, now);
        }

        try
        {
            // Like a real capability, a call that is still running stops when it is cancelled; one that already finished keeps its result.
            return await Behavior(request).WaitAsync(cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}

internal sealed class FakeFacts : IAgentFacts
{
    public AgentFact Fact { get; set; } = AgentFact.Unknown;

    public AgentFact Lookup(string executionRef) => Fact;
}

internal sealed class Rig
{
    public InMemoryAgentRunStore Store { get; } = new();
    public ScriptModel Model { get; } = new();
    public ScriptExecutor Executor { get; } = new();
    public FakeFacts Facts { get; } = new();
    public FakeCatalog Catalog { get; } = new();
    public List<AgentNotice> Notices { get; } = [];

    public AgentRuntime Runtime(AgentLimits? limits = null)
    {
        var runtime = new AgentRuntime(Store, Model, Executor, Catalog, Facts, limits, autoRun: false);
        runtime.Notice += n =>
        {
            lock (Notices)
            {
                Notices.Add(n);
            }
        };
        return runtime;
    }

    public static async Task<AgentRun> Run(AgentRuntime runtime, string goal = "Find the largest files", string origin = "desktop")
    {
        var started = runtime.Start(goal, origin);
        Assert.Equal(StartOutcome.Started, started.Outcome);
        await runtime.DriveAsync(started.Run!.Id, CancellationToken.None);
        return runtime.Get(started.Run.Id)!;
    }

    /// <summary>A run as it was left in the database: planned, with the first step in the given state.</summary>
    public AgentRun Seed(RunStatus status, StepStatus firstStep, bool invoked = false)
    {
        var now = DateTimeOffset.UtcNow;
        var run = new AgentRun
        {
            Id = "seed" + Guid.NewGuid().ToString("N"),
            Ref = Store.NextRef(),
            Goal = "seeded goal",
            Origin = "desktop",
            CreatedUtc = now,
            UpdatedUtc = now,
            Status = status,
            NeedsPlan = false,
            PlanGeneration = 1,
            Objective = "o",
            Steps =
            [
                new AgentStep { Id = "s1", Sequence = 1, Description = "list the files", Family = "files", Status = firstStep, Attempts = 1, Invoked = invoked, Call = new AgentToolCall("c1", "fs_search", "{\"n\":1}") },
                new AgentStep { Id = "s2", Sequence = 2, Description = "inspect the largest", Family = "files", Status = StepStatus.Pending },
            ],
        };
        Assert.True(Store.Insert(run));
        return run;
    }
}

public class AgentRunLifecycleTests
{
    [Fact]
    public async Task A_goal_is_planned_executed_step_by_step_observed_and_completed_with_a_result()
    {
        var rig = new Rig();
        var runtime = rig.Runtime();

        var run = await Rig.Run(runtime);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.All(run.Steps, s => Assert.Equal(StepStatus.Succeeded, s.Status));
        Assert.Equal(2, run.Steps.Count);
        Assert.True(run.Result!.Succeeded);
        Assert.Equal("All done.", run.Result.Summary);
        Assert.Equal([AgentRequestMode.Plan, AgentRequestMode.ToolSelect, AgentRequestMode.ToolSelect, AgentRequestMode.Finalize], rig.Model.Modes);
        Assert.Equal(2, rig.Executor.Requests.Count);
        Assert.Equal("objective", run.Objective);
        var kinds = rig.Store.Events(run.Id).Select(e => e.Kind).ToList();
        Assert.Equal(AgentEventKind.RunCreated, kinds[0]);
        Assert.Contains(AgentEventKind.PlanCreated, kinds);
        Assert.Equal(2, kinds.Count(k => k == AgentEventKind.StepSucceeded));
        Assert.Equal(AgentEventKind.Completed, kinds[^1]);
    }

    [Fact]
    public async Task Each_model_request_carries_only_the_tools_of_its_step_family()
    {
        var rig = new Rig();

        await Rig.Run(rig.Runtime());

        Assert.Empty(rig.Model.ToolsSeen[0]);
        Assert.Equal(["fs_search", "fs_info", "fs_delete"], rig.Model.ToolsSeen[1].Select(t => t.Name));
        Assert.DoesNotContain(rig.Model.ToolsSeen, tools => tools.Any(t => t.Name is "browser_page" or "schedule_create"));
    }

    [Fact]
    public void Starting_the_same_request_twice_is_one_run_by_key_and_by_active_goal()
    {
        var rig = new Rig();
        var runtime = rig.Runtime();

        var first = runtime.Start("clean the report", "telegram", "tg:42");
        var replay = runtime.Start("clean the report", "telegram", "tg:42");
        var retype = runtime.Start("Clean The Report", "telegram");

        Assert.Equal(StartOutcome.Started, first.Outcome);
        Assert.Equal(StartOutcome.Existing, replay.Outcome);
        Assert.Equal(first.Run!.Id, replay.Run!.Id);
        Assert.Equal(StartOutcome.Existing, retype.Outcome);
        Assert.Single(runtime.Active());
    }

    [Fact]
    public void Only_a_bounded_number_of_runs_may_be_active_and_an_empty_goal_is_invalid()
    {
        var rig = new Rig();
        var runtime = rig.Runtime(new AgentLimits { MaxActiveRuns = 2 });

        Assert.Equal(StartOutcome.Invalid, runtime.Start("   ", "desktop").Outcome);
        Assert.Equal(StartOutcome.Started, runtime.Start("one", "desktop").Outcome);
        Assert.Equal(StartOutcome.Started, runtime.Start("two", "desktop").Outcome);
        Assert.Equal(StartOutcome.TooManyActive, runtime.Start("three", "desktop").Outcome);
    }

    [Fact]
    public async Task A_pause_is_applied_between_steps_survives_a_restart_and_resume_continues_the_same_run()
    {
        var rig = new Rig();
        var runtime = rig.Runtime();
        var started = runtime.Start("Find the largest files", "desktop");
        rig.Executor.Behavior = request =>
        {
            if (request.StepSequence == 1)
            {
                runtime.Pause(request.RunId);
            }

            return Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"ok\":true}"));
        };

        await runtime.DriveAsync(started.Run!.Id, CancellationToken.None);

        Assert.Equal(RunStatus.Paused, runtime.Get(started.Run.Id)!.Status);
        Assert.Single(rig.Executor.Requests);

        var restarted = rig.Runtime();
        restarted.Recover();
        Assert.Equal(RunStatus.Paused, restarted.Get(started.Run.Id)!.Status);

        Assert.True(restarted.Resume(started.Run.Id));
        await restarted.DriveAsync(started.Run.Id, CancellationToken.None);
        Assert.Equal(RunStatus.Completed, restarted.Get(started.Run.Id)!.Status);
        Assert.Equal(2, rig.Executor.Requests.Count);
    }

    [Fact]
    public async Task A_cancelled_or_completed_run_never_resurrects()
    {
        var rig = new Rig();
        var runtime = rig.Runtime();
        var completed = await Rig.Run(runtime);
        var open = runtime.Start("another goal", "desktop").Run!;

        Assert.True(runtime.Cancel(open.Id));

        foreach (var id in new[] { completed.Id, open.Id })
        {
            var before = runtime.Get(id)!.Status;
            Assert.False(runtime.Resume(id));
            Assert.False(runtime.Answer(id, "continue"));
            Assert.False(runtime.Pause(id));
            Assert.False(runtime.Cancel(id));
            await runtime.DriveAsync(id, CancellationToken.None);
            var restarted = rig.Runtime();
            restarted.Recover();
            Assert.Equal(before, restarted.Get(id)!.Status);
        }

        Assert.Equal(RunStatus.Cancelled, runtime.Get(open.Id)!.Status);
        Assert.Equal(RunStatus.Completed, runtime.Get(completed.Id)!.Status);
    }

    [Fact]
    public async Task Cancelling_during_a_step_stops_the_run_and_cancels_the_unfinished_steps()
    {
        var rig = new Rig();
        var runtime = rig.Runtime();
        var started = runtime.Start("Find the largest files", "desktop");
        rig.Executor.Behavior = async request =>
        {
            runtime.Cancel(request.RunId);
            await Task.Delay(Timeout.Infinite);
            return new AgentToolOutcome(AgentDisposition.Succeeded, true, "{}");
        };

        await runtime.DriveAsync(started.Run!.Id, CancellationToken.None);

        var run = runtime.Get(started.Run.Id)!;
        Assert.Equal(RunStatus.Cancelled, run.Status);
        Assert.DoesNotContain(run.Steps, s => s.Status is StepStatus.Pending or StepStatus.Ready or StepStatus.Running);
    }

    [Fact]
    public async Task After_a_restart_a_step_that_was_running_but_never_invoked_is_run_again_and_the_run_completes()
    {
        var rig = new Rig();
        var seeded = rig.Seed(RunStatus.Running, StepStatus.Running);
        var restarted = rig.Runtime();

        restarted.Recover();
        await restarted.DriveAsync(seeded.Id, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, restarted.Get(seeded.Id)!.Status);
        Assert.Equal(2, rig.Executor.Requests.Count);
        Assert.Equal("c1", rig.Executor.Requests[0].Call.Id);
    }

    [Fact]
    public async Task After_a_restart_a_step_that_may_have_changed_something_is_never_replayed_the_owner_is_asked()
    {
        var rig = new Rig();
        var seeded = rig.Seed(RunStatus.Running, StepStatus.Running, invoked: true);
        var restarted = rig.Runtime();

        restarted.Recover();
        await restarted.DriveAsync(seeded.Id, CancellationToken.None);

        var run = restarted.Get(seeded.Id)!;
        Assert.Equal(RunStatus.WaitingInput, run.Status);
        Assert.Equal(StepStatus.Uncertain, run.Steps[0].Status);
        Assert.Empty(rig.Executor.Requests);
        Assert.Contains("can't be sure", run.Question);
    }

    [Theory]
    [InlineData(RunStatus.Paused)]
    [InlineData(RunStatus.WaitingInput)]
    public void Paused_and_waiting_runs_stay_exactly_as_they_were_after_a_restart(RunStatus status)
    {
        var rig = new Rig();
        var seeded = rig.Seed(status, StepStatus.Ready);

        rig.Runtime().Recover();

        var run = rig.Store.Get(seeded.Id)!;
        Assert.Equal(status, run.Status);
        Assert.Equal(StepStatus.Ready, run.Steps[0].Status);
        Assert.Equal(seeded.Version, run.Version);
    }

    [Fact]
    public async Task A_pause_that_was_asked_but_not_yet_applied_is_applied_after_a_restart()
    {
        var rig = new Rig();
        var seeded = rig.Seed(RunStatus.Running, StepStatus.Running);
        var stored = rig.Store.Get(seeded.Id)!;
        stored.Control = ControlRequest.Pause;
        Assert.True(rig.Store.Update(stored, stored.Version));
        var restarted = rig.Runtime();

        restarted.Recover();
        await restarted.DriveAsync(seeded.Id, CancellationToken.None);

        Assert.Equal(RunStatus.Paused, restarted.Get(seeded.Id)!.Status);
        Assert.Empty(rig.Executor.Requests);
    }

    [Fact]
    public async Task A_run_created_but_not_yet_planned_is_planned_after_a_restart()
    {
        var rig = new Rig();
        var runtime = rig.Runtime();
        var created = runtime.Start("Find the largest files", "desktop").Run!;
        var restarted = rig.Runtime();

        restarted.Recover();
        await restarted.DriveAsync(created.Id, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, restarted.Get(created.Id)!.Status);
    }

    [Fact]
    public async Task The_summary_reports_progress_for_a_client_list()
    {
        var rig = new Rig();
        var runtime = rig.Runtime();
        var run = await Rig.Run(runtime);

        var summary = Assert.Single(runtime.Summaries(activeOnly: false));

        Assert.Equal(run.Ref, summary.Ref);
        Assert.Equal(RunStatus.Completed, summary.Status);
        Assert.Equal((2, 2), (summary.StepsDone, summary.StepsTotal));
        Assert.Equal("All done.", summary.Result);
        Assert.Empty(runtime.Summaries(activeOnly: true));
    }
}

public class AgentPlanningTests
{
    private static readonly FakeCatalog Catalog = new();

    private static string Plan(params string[] steps) =>
        "{\"objective\":\"o\",\"steps\":[" + string.Join(",", steps) + "]}";

    [Theory]
    [InlineData("{\"objective\":\"o\",\"steps\":[{\"description\":\"x\",\"family\":\"registry_editor\"}]}", "unknown family")]
    [InlineData("{\"steps\":[{\"description\":\"x\",\"family\":\"files\",\"tool\":\"rm_everything\"}]}", "unknown tool")]
    [InlineData("{\"steps\":[{\"description\":\"x\",\"family\":\"files\",\"command\":\"del *.*\"}]}", "unsupported step property")]
    [InlineData("{\"steps\":[{\"description\":\"run powershell -c Remove-Item\",\"family\":\"files\"}]}", "unsupported action")]
    [InlineData("{\"steps\":[{\"description\":\"\",\"family\":\"files\"}]}", "step description missing or too long")]
    [InlineData("{\"steps\":[]}", "empty plan")]
    [InlineData("{\"objective\":\"o\"}", "no steps")]
    [InlineData("not json", "not a JSON object")]
    [InlineData("{broken}", "malformed JSON")]
    public void Malformed_or_unsupported_plans_are_refused(string answer, string error)
    {
        var parsed = AgentPlanParser.Parse(answer, Catalog, 5);

        Assert.Null(parsed.Plan);
        Assert.Equal(error, parsed.Error);
    }

    [Fact]
    public void A_plan_over_the_step_limit_is_refused_and_a_valid_one_is_read()
    {
        var many = Plan(Enumerable.Repeat("{\"description\":\"x\",\"family\":\"files\"}", 6).ToArray());

        Assert.Equal("too many steps (max 5)", AgentPlanParser.Parse(many, Catalog, 5).Error);
        var ok = AgentPlanParser.Parse("```json\n" + Plan("{\"description\":\"list\",\"family\":\"files\",\"tool\":\"fs_search\"}", "{\"description\":\"think\",\"family\":\"none\"}") + "\n```", Catalog, 5);
        Assert.Equal([("list", "files"), ("think", null)], ok.Plan!.Steps.Select(s => (s.Description, s.Family)));
    }

    [Fact]
    public void The_planner_may_ask_the_owner_one_question_instead_of_planning()
    {
        var parsed = AgentPlanParser.Parse("{\"ask\":\"Which folder?\"}", Catalog, 5);

        Assert.Equal("Which folder?", parsed.Question);
        Assert.Null(parsed.Plan);
    }

    [Fact]
    public async Task A_planner_that_answers_badly_twice_fails_the_run_and_once_is_corrected()
    {
        var rig = new Rig();
        rig.Model.Behavior = (_, _, _, _) => new AgentModelReply("I will just do it", []);
        var failed = await Rig.Run(rig.Runtime());
        Assert.Equal(RunStatus.Failed, failed.Status);
        Assert.Contains("no valid plan", failed.FailureSummary);
        Assert.Equal(2, rig.Model.Calls);

        var second = new Rig();
        second.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.Plan && call == 1
            ? new AgentModelReply("nonsense", [])
            : ScriptModel.Default(mode, messages, tools, call);
        var recovered = await Rig.Run(second.Runtime());
        Assert.Equal(RunStatus.Completed, recovered.Status);
    }

    [Fact]
    public async Task A_planner_question_puts_the_run_in_waiting_input_and_the_answer_resumes_the_same_run()
    {
        var rig = new Rig();
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.Plan && call == 1
            ? new AgentModelReply("{\"ask\":\"Which folder?\"}", [])
            : ScriptModel.Default(mode, messages, tools, call);
        var runtime = rig.Runtime();

        var waiting = await Rig.Run(runtime);

        Assert.Equal(RunStatus.WaitingInput, waiting.Status);
        Assert.Equal("Which folder?", waiting.Question);
        Assert.Contains(rig.Notices, n => n.Status == RunStatus.WaitingInput && n.Text == "Which folder?");

        var restarted = rig.Runtime();
        restarted.Recover();
        Assert.Equal(RunStatus.WaitingInput, restarted.Get(waiting.Id)!.Status);
        Assert.True(restarted.Answer(waiting.Id, "Downloads"));
        await restarted.DriveAsync(waiting.Id, CancellationToken.None);
        var done = restarted.Get(waiting.Id)!;
        Assert.Equal(RunStatus.Completed, done.Status);
        Assert.Equal(waiting.Id, done.Id);
        Assert.Contains("Downloads", done.Notes);
    }

    [Fact]
    public async Task A_failed_step_replans_within_the_budget_and_the_run_can_still_complete()
    {
        var rig = new Rig();
        rig.Executor.Behavior = request => Task.FromResult(request.StepSequence == 1
            ? new AgentToolOutcome(AgentDisposition.KnownFailure, false, "{\"error\":\"path not found\"}")
            : new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"ok\":true}"));

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(1, run.Replans);
        Assert.Contains(AgentRequestMode.Replan, rig.Model.Modes);
        Assert.Equal(StepStatus.Failed, run.Steps[0].Status);
        Assert.Contains(run.Result!.Skipped, s => s.StartsWith("failed:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replanning_is_bounded_and_a_step_that_never_works_ends_the_run_as_failed_not_completed()
    {
        var rig = new Rig();
        rig.Executor.Behavior = _ => Task.FromResult(new AgentToolOutcome(AgentDisposition.KnownFailure, false, "{\"error\":\"nope\"}"));
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.ToolSelect
            ? new AgentModelReply(null, [new AgentToolCall("c" + call, "fs_search", "{\"try\":" + call + "}")])
            : ScriptModel.Default(mode, messages, tools, call);

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(3, run.Replans);
        Assert.False(run.Result!.Succeeded);
        Assert.Contains("re-plan budget", run.FailureSummary);
    }

    [Fact]
    public async Task Choosing_the_same_action_again_and_again_stops_the_run()
    {
        var rig = new Rig();
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.ToolSelect
            ? new AgentModelReply(null, [new AgentToolCall("c" + call, "fs_search", "{\"b\":2,\"a\":1}")])
            : mode == AgentRequestMode.Plan
                ? new AgentModelReply(ScriptModel.PlanJson(("a", "files"), ("b", "files"), ("c", "files"), ("d", "files")), [])
                : ScriptModel.Default(mode, messages, tools, call);

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("loop detected", run.FailureSummary);
        Assert.Equal(2, rig.Executor.Requests.Count);
    }

    [Fact]
    public async Task A_tool_outside_the_step_family_is_never_executed()
    {
        var rig = new Rig();
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.ToolSelect
            ? new AgentModelReply(null, [new AgentToolCall("c", "powershell_run", "{}")])
            : ScriptModel.Default(mode, messages, tools, call);

        var run = await Rig.Run(rig.Runtime());

        Assert.Empty(rig.Executor.Requests);
        Assert.Equal(RunStatus.Failed, run.Status);
    }

    [Fact]
    public async Task The_model_turn_budget_stops_the_run_instead_of_spinning()
    {
        var rig = new Rig();

        var run = await Rig.Run(rig.Runtime(new AgentLimits { MaxModelTurns = 2 }));

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("budget", run.FailureSummary);
        Assert.True(rig.Model.Calls <= 3);
    }

    [Fact]
    public async Task A_model_that_cannot_choose_a_tool_asks_the_owner_when_it_says_so()
    {
        var rig = new Rig();
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.ToolSelect
            ? new AgentModelReply("{\"decision\":\"ask\",\"text\":\"Which drive?\"}", [])
            : ScriptModel.Default(mode, messages, tools, call);

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.WaitingInput, run.Status);
        Assert.Equal("Which drive?", run.Question);
        Assert.Empty(rig.Executor.Requests);
    }
}

public class AgentPolicyTests
{
    [Fact]
    public async Task A_protected_step_is_saved_as_waiting_for_approval_before_the_owner_is_asked_and_runs_once_after_approval()
    {
        var rig = new Rig();
        var runtime = rig.Runtime();
        RunStatus? statusWhenAsked = null;
        StepStatus? stepWhenAsked = null;
        rig.Executor.Behavior = async request =>
        {
            await request.Hooks.ApprovalRequested!("Delete the old report");
            var saved = rig.Store.Get(request.RunId)!;
            statusWhenAsked ??= saved.Status;
            stepWhenAsked ??= saved.Steps.First(s => s.Id == request.StepId).Status;
            await request.Hooks.ApprovalResolved!(true);
            request.Hooks.Invoking!("fs_delete");
            return new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"deleted\":1}", "task-1");
        };
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.Plan
            ? new AgentModelReply(ScriptModel.PlanJson(("delete the old report", "files")), [])
            : ScriptModel.Default(mode, messages, tools, call);

        var run = await Rig.Run(runtime);

        Assert.Equal(RunStatus.WaitingApproval, statusWhenAsked);
        Assert.Equal(StepStatus.WaitingApproval, stepWhenAsked);
        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Single(rig.Executor.Requests);
        Assert.True(run.Steps[0].Invoked);
        Assert.Equal("task-1", run.Steps[0].ExecutionRef);
        var kinds = rig.Store.Events(run.Id).Select(e => e.Kind).ToList();
        Assert.True(kinds.IndexOf(AgentEventKind.ApprovalRequested) < kinds.IndexOf(AgentEventKind.ApprovalGranted));
        Assert.Contains(rig.Notices, n => n.Status == RunStatus.WaitingApproval);
    }

    [Fact]
    public async Task A_denied_step_is_never_executed_again_and_the_planner_chooses_another_path()
    {
        var rig = new Rig();
        var denied = 0;
        rig.Executor.Behavior = request =>
        {
            if (request.Call.Tool == "fs_search" && denied == 0)
            {
                denied++;
                return Task.FromResult(new AgentToolOutcome(AgentDisposition.PolicyDenied, false, "{\"error\":\"The owner denied\"}"));
            }

            return Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"ok\":true}"));
        };
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.ToolSelect
            ? new AgentModelReply(null, [new AgentToolCall("c" + call, call == 2 ? "fs_search" : "fs_info", "{\"call\":" + call + "}")])
            : ScriptModel.Default(mode, messages, tools, call);

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(1, rig.Executor.Requests.Count(r => r.Call.Tool == "fs_search"));
        Assert.Equal("denied", run.Steps[0].FailureCategory);
        Assert.Contains("list the files", run.Result!.Skipped);
    }

    [Fact]
    public async Task When_the_owner_keeps_denying_and_replans_run_out_the_run_asks_instead_of_retrying()
    {
        var rig = new Rig();
        rig.Executor.Behavior = _ => Task.FromResult(new AgentToolOutcome(AgentDisposition.PolicyDenied, false, "{\"error\":\"denied\"}"));
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.ToolSelect
            ? new AgentModelReply(null, [new AgentToolCall("c" + call, "fs_search", "{\"v\":" + call + "}")])
            : ScriptModel.Default(mode, messages, tools, call);

        var run = await Rig.Run(rig.Runtime(new AgentLimits { MaxReplans = 1 }));

        Assert.Equal(RunStatus.WaitingInput, run.Status);
        Assert.Contains("declined", run.Question);
        Assert.Equal(2, rig.Executor.Requests.Count);
    }

    [Fact]
    public async Task An_unknown_outcome_is_never_replayed_it_waits_for_the_owner()
    {
        var rig = new Rig();
        rig.Executor.Behavior = request =>
        {
            request.Hooks.Invoking!("fs_delete");
            return Task.FromResult(new AgentToolOutcome(AgentDisposition.UnknownOutcome, false, "{}", "task-9"));
        };
        var runtime = rig.Runtime();

        var run = await Rig.Run(runtime);

        Assert.Equal(RunStatus.WaitingInput, run.Status);
        Assert.Equal(StepStatus.Uncertain, run.Steps[0].Status);
        Assert.Equal("task-9", run.Steps[0].ExecutionRef);
        Assert.Single(rig.Executor.Requests);
        await runtime.DriveAsync(run.Id, CancellationToken.None);
        var restarted = rig.Runtime();
        restarted.Recover();
        await restarted.DriveAsync(run.Id, CancellationToken.None);
        Assert.Single(rig.Executor.Requests);
        Assert.False(restarted.Answer(run.Id, "maybe"));
    }

    [Theory]
    [InlineData("continue", 2)]
    [InlineData("skip", 2)]
    [InlineData("retry", 3)]
    public async Task The_owner_decides_what_happens_to_an_uncertain_step(string answer, int executions)
    {
        var rig = new Rig();
        var first = true;
        rig.Executor.Behavior = request =>
        {
            request.Hooks.Invoking!("fs_delete");
            if (first)
            {
                first = false;
                return Task.FromResult(new AgentToolOutcome(AgentDisposition.UnknownOutcome, false, "{}", "task-9"));
            }

            return Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"ok\":true}"));
        };
        var runtime = rig.Runtime();
        var waiting = await Rig.Run(runtime);
        Assert.Equal(RunStatus.WaitingInput, waiting.Status);

        Assert.True(runtime.Answer(waiting.Id, answer));
        await runtime.DriveAsync(waiting.Id, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, runtime.Get(waiting.Id)!.Status);
        Assert.Equal(executions, rig.Executor.Requests.Count);
    }

    [Theory]
    [InlineData(AgentFact.Succeeded, 2)]
    [InlineData(AgentFact.NotInvoked, 3)]
    public async Task The_execution_record_settles_an_uncertain_step_after_a_restart_without_asking(AgentFact fact, int executions)
    {
        var rig = new Rig();
        var first = true;
        rig.Executor.Behavior = request =>
        {
            if (first)
            {
                first = false;
                request.Hooks.Invoking!("fs_delete");
                request.Hooks.TaskCreated!("task-5");
                throw new InvalidOperationException("the process died");
            }

            return Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"ok\":true}"));
        };
        var runtime = rig.Runtime();
        var waiting = await Rig.Run(runtime);
        Assert.Equal(RunStatus.WaitingInput, waiting.Status);

        // The record now says what happened, and the run is found "running" as a crash would leave it.
        var stored = rig.Store.Get(waiting.Id)!;
        stored.Status = RunStatus.Running;
        stored.Question = null;
        Assert.True(rig.Store.Update(stored, stored.Version));
        rig.Facts.Fact = fact;
        var restarted = rig.Runtime();
        restarted.Recover();
        await restarted.DriveAsync(waiting.Id, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, restarted.Get(waiting.Id)!.Status);
        Assert.Equal(executions, rig.Executor.Requests.Count);
    }

    [Fact]
    public async Task A_step_that_was_unavailable_before_execution_is_retried_once_then_handled_as_a_failure()
    {
        var rig = new Rig();
        rig.Executor.Behavior = _ => Task.FromResult(new AgentToolOutcome(AgentDisposition.UnavailableBeforeExecution, false, "{\"error\":\"runtime unavailable\"}"));
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.ToolSelect
            ? new AgentModelReply(null, [new AgentToolCall("c" + call, "fs_search", "{\"v\":" + call + "}")])
            : ScriptModel.Default(mode, messages, tools, call);

        var run = await Rig.Run(rig.Runtime(new AgentLimits { MaxReplans = 0 }));

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(2, rig.Executor.Requests.Count);
        Assert.Equal(2, run.Steps[0].Attempts);
    }

    [Fact]
    public async Task A_waiting_approval_survives_a_restart_and_asks_again_for_exactly_the_same_call()
    {
        var rig = new Rig();
        var runtime = rig.Runtime();
        var started = runtime.Start("delete the old report", "desktop");
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.Plan
            ? new AgentModelReply(ScriptModel.PlanJson(("delete the old report", "files")), [])
            : ScriptModel.Default(mode, messages, tools, call);
        var never = new TaskCompletionSource();
        rig.Executor.Behavior = async request =>
        {
            await request.Hooks.ApprovalRequested!("Delete the old report");
            await never.Task;
            return new AgentToolOutcome(AgentDisposition.Succeeded, true, "{}");
        };
        using var stop = new CancellationTokenSource();
        var drive = runtime.DriveAsync(started.Run!.Id, stop.Token);
        while (rig.Store.Get(started.Run.Id)!.Status != RunStatus.WaitingApproval)
        {
            await Task.Delay(10);
        }

        // The process stops while the approval is pending.
        await stop.CancelAsync();
        await drive;
        var firstCall = rig.Executor.Requests[0].Call;
        Assert.Equal(RunStatus.WaitingApproval, rig.Store.Get(started.Run.Id)!.Status);

        rig.Executor.Behavior = async request =>
        {
            await request.Hooks.ApprovalRequested!("Delete the old report");
            await request.Hooks.ApprovalResolved!(true);
            return new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"deleted\":1}");
        };
        var restarted = rig.Runtime();
        restarted.Recover();
        await restarted.DriveAsync(started.Run.Id, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, restarted.Get(started.Run.Id)!.Status);
        Assert.Equal(firstCall, rig.Executor.Requests[1].Call);
        Assert.Equal(2, rig.Executor.Requests.Count);
    }

    [Fact]
    public async Task Events_and_notices_never_carry_tool_arguments_or_raw_results()
    {
        var rig = new Rig();
        rig.Executor.Behavior = _ => Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"secret\":\"SECRET-RESULT\"}"));
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.ToolSelect
            ? new AgentModelReply(null, [new AgentToolCall("c" + call, "fs_search", "{\"path\":\"SECRET-ARGUMENT\",\"v\":" + call + "}")])
            : ScriptModel.Default(mode, messages, tools, call);

        var run = await Rig.Run(rig.Runtime());

        Assert.DoesNotContain(rig.Store.Events(run.Id), e => e.Data.Contains("SECRET", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Notices, n => n.Text.Contains("SECRET-ARGUMENT", StringComparison.Ordinal));
    }
}

public class AgentCapabilityAndProviderTests
{
    [Fact]
    public async Task Agent_only_scheduling_and_personal_agent_capabilities_are_used_through_the_same_executor()
    {
        var rig = new Rig();
        rig.Model.Behavior = (mode, messages, tools, call) => mode switch
        {
            AgentRequestMode.Plan => new AgentModelReply(ScriptModel.PlanJson(("note the focus", "personal_agent"), ("remind me tomorrow", "scheduling")), []),
            AgentRequestMode.ToolSelect => new AgentModelReply(null, [new AgentToolCall("c" + call, tools[0].Name, "{\"v\":" + call + "}")]),
            _ => ScriptModel.Default(mode, messages, tools, call),
        };

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(["agent_do", "schedule_create"], rig.Executor.Requests.Select(r => r.Call.Tool));
    }

    [Fact]
    public async Task A_browser_read_workflow_runs_through_bounded_browser_tools_then_reasons_over_the_result()
    {
        var rig = new Rig();
        rig.Model.Behavior = (mode, messages, tools, call) => mode switch
        {
            AgentRequestMode.Plan => new AgentModelReply(ScriptModel.PlanJson(("read the documentation page", "browser"), ("summarize", null)), []),
            AgentRequestMode.ToolSelect => new AgentModelReply(null, [new AgentToolCall("c" + call, "browser_page", "{\"view\":\"text\"}")]),
            _ => ScriptModel.Default(mode, messages, tools, call),
        };

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(StepStatus.Succeeded, run.Steps[1].Status);
        Assert.Equal([AgentRequestMode.Plan, AgentRequestMode.ToolSelect, AgentRequestMode.SummarizeObservation, AgentRequestMode.Finalize], rig.Model.Modes);
        Assert.Equal(["browser_page"], rig.Executor.Requests.Select(r => r.Call.Tool));
    }

    [Fact]
    public async Task A_huge_result_becomes_a_small_observation_that_says_it_was_cut()
    {
        var rig = new Rig();
        var huge = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 10_000).Select(i => "{\"name\":\"file" + i + "\",\"size\":" + i + "}")) + "]}";
        rig.Executor.Behavior = _ => Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, huge));
        var runtime = rig.Runtime();

        var run = await Rig.Run(runtime);

        Assert.All(run.Steps, s => Assert.True(s.Observation!.Length <= runtime.Limits.MaxObservationChars));
        Assert.Contains("not shown", run.Steps[0].Observation);
        Assert.Equal(ObservationCompleteness.Partial, run.Steps[0].ObservationCompleteness);
    }

    [Fact]
    public async Task When_the_model_is_unavailable_the_run_pauses_instead_of_spinning_and_resumes_when_it_is_back()
    {
        var rig = new Rig();
        var available = false;
        rig.Model.Behavior = (mode, messages, tools, call) => available ? ScriptModel.Default(mode, messages, tools, call) : throw new AgentModelUnavailableException("all providers down");
        var runtime = rig.Runtime();

        var paused = await Rig.Run(runtime);

        Assert.Equal(RunStatus.Paused, paused.Status);
        Assert.Equal(1, rig.Model.Calls);
        Assert.Contains(rig.Notices, n => n.Status == RunStatus.Paused && n.Text.Contains("resume", StringComparison.OrdinalIgnoreCase));

        available = true;
        Assert.True(runtime.Resume(paused.Id));
        await runtime.DriveAsync(paused.Id, CancellationToken.None);
        Assert.Equal(RunStatus.Completed, runtime.Get(paused.Id)!.Status);
    }

    [Fact]
    public async Task A_provider_change_in_the_middle_of_a_run_is_invisible_to_the_run()
    {
        var rig = new Rig();
        var providers = new List<string>();
        rig.Model.Behavior = (mode, messages, tools, call) =>
        {
            providers.Add(call <= 2 ? "groq" : "cloudflare");
            return ScriptModel.Default(mode, messages, tools, call) with { Model = providers[^1] };
        };

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Contains("groq", providers);
        Assert.Contains("cloudflare", providers);
    }

    [Fact]
    public async Task Runs_work_one_at_a_time_when_one_slot_is_allowed_and_one_run_never_has_two_drivers()
    {
        var rig = new Rig();
        rig.Executor.Behavior = async _ =>
        {
            await Task.Delay(20);
            return new AgentToolOutcome(AgentDisposition.Succeeded, true, "{\"ok\":true}");
        };
        var runtime = rig.Runtime(new AgentLimits { MaxConcurrentDrives = 1 });
        var a = runtime.Start("goal a", "desktop").Run!;
        var b = runtime.Start("goal b", "telegram").Run!;
        rig.Model.Behavior = (mode, messages, tools, call) => mode == AgentRequestMode.ToolSelect
            ? new AgentModelReply(null, [new AgentToolCall("c" + call, "fs_search", "{\"call\":" + call + "}")])
            : ScriptModel.Default(mode, messages, tools, call);

        await Task.WhenAll(runtime.DriveAsync(a.Id, CancellationToken.None), runtime.DriveAsync(b.Id, CancellationToken.None), runtime.DriveAsync(a.Id, CancellationToken.None));

        Assert.Equal(1, rig.Executor.MaxInFlight);
        Assert.Equal(RunStatus.Completed, runtime.Get(a.Id)!.Status);
        Assert.Equal(RunStatus.Completed, runtime.Get(b.Id)!.Status);
        Assert.Equal(4, rig.Executor.Requests.Count);
    }

    [Theory]
    [InlineData("desktop")]
    [InlineData("telegram")]
    [InlineData("voice")]
    [InlineData("scheduled")]
    public async Task Every_origin_executes_identically_and_the_origin_only_tags_delivery(string origin)
    {
        var rig = new Rig();
        var runtime = rig.Runtime();

        var run = await Rig.Run(runtime, origin: origin);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(origin, run.Origin);
        Assert.All(rig.Executor.Requests, r => Assert.Equal(origin, r.Origin));
        Assert.Equal(origin, rig.Notices[^1].Origin);
    }

    private static readonly AsyncLocal<string?> Ambient = new();

    [Fact]
    public async Task A_run_started_in_the_background_does_not_inherit_the_ambient_state_of_whoever_started_it()
    {
        var rig = new Rig();
        string? seen = "not-run";
        rig.Executor.Behavior = _ =>
        {
            seen = Ambient.Value;
            return Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, "{}"));
        };
        var runtime = new AgentRuntime(rig.Store, rig.Model, rig.Executor, rig.Catalog, rig.Facts);
        Ambient.Value = "the starting command's trace";

        var started = runtime.Start("Find the largest files", "scheduled");
        await runtime.WhenIdleAsync();

        Assert.Null(seen);
        Assert.Equal(RunStatus.Completed, runtime.Get(started.Run!.Id)!.Status);
        Ambient.Value = null;
    }

    [Fact]
    public void The_agent_domain_has_no_dependency_on_the_rest_of_jarvis_the_system_or_a_process_api()
    {
        var references = typeof(AgentRuntime).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(references, r => r.StartsWith("Jarvis.", StringComparison.Ordinal));
        Assert.DoesNotContain(references, r => r is "System.Diagnostics.Process" or "Microsoft.Win32.Registry" or "System.Management" or "Microsoft.Data.Sqlite");
    }
}
