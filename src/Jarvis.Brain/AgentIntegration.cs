using System.Text.Json;
using Jarvis.Agents;

namespace Jarvis.Brain;

/// <summary>
/// The capabilities an agent run may plan and call, built from the ONE tool registry. It is the ordinary family catalog (minus the memory
/// family, whose tools can write) plus a few agent-only families whose tools stay hidden from ordinary conversation:
/// scheduling, the personal agent, and read-only memory. Nothing here executes; execution is always the normal pipeline.
/// </summary>
public sealed class BrainAgentCatalog(ToolRegistry registry) : IAgentCatalog
{
    private static readonly (string Id, string Description, string[] Tools)[] AgentOnly =
    [
        ("scheduling", "create, list and change reminders and scheduled follow-ups (agent only)", [ScheduleTools.Create, ScheduleTools.List, ScheduleTools.Change]),
        ("personal_agent", "read or update the owner's projects, goals, follow-ups and focus (agent only)", [AgentTools.Do]),
        ("memory_read", "search and list what the owner asked JARVIS to remember; read only (agent only)", [MemoryTools.Search, MemoryTools.List]),
    ];

    public IReadOnlyList<AgentFamily> Families { get; } =
    [
        .. ToolFamilies.All.Where(f => f.Id != "memory").Select(f => new AgentFamily(f.Id, f.Description)),
        .. AgentOnly.Select(f => new AgentFamily(f.Id, f.Description)),
    ];

    public IReadOnlyList<AgentToolSpec> ToolsOf(string familyId)
    {
        var names = ToolFamilies.All.FirstOrDefault(f => f.Id == familyId && f.Id != "memory")?.Tools
            ?? AgentOnly.FirstOrDefault(f => f.Id == familyId).Tools
            ?? [];
        var specs = new List<AgentToolSpec>();
        var used = 0;
        foreach (var name in names)
        {
            if (registry.DefinitionOf(name) is not { } definition)
            {
                continue;
            }

            var cost = definition.Name.Length + definition.Description.Length + definition.ParametersSchemaJson.Length;
            if (used + cost > ToolFamilies.SchemaBudgetCharacters)
            {
                break;
            }

            used += cost;
            specs.Add(new AgentToolSpec(definition.Name, definition.Description, definition.ParametersSchemaJson));
        }

        return specs;
    }

    /// <summary>True when the tool belongs to some agent family (the executor refuses anything else).</summary>
    public bool Contains(string tool) => Families.Any(f => ToolsOf(f.Id).Any(t => t.Name == tool));
}

/// <summary>The agent's model port over the ordinary provider chain: free-first, bounded, never a paid fallback. Failures pause the run; they never spin.</summary>
public sealed class BrainAgentModel(ILlmClient llm) : IAgentModel
{
    public async Task<AgentModelReply> CompleteAsync(
        AgentRequestMode mode, IReadOnlyList<AgentMessage> messages, IReadOnlyList<AgentToolSpec> tools, CancellationToken cancellationToken)
    {
        var chat = messages.Select(m => new ChatMessage(m.Role switch { "system" => ChatRole.System, "assistant" => ChatRole.Assistant, _ => ChatRole.User }, m.Text)).ToList();
        var definitions = tools.Select(t => new LlmToolDefinition(t.Name, t.Description, t.SchemaJson)).ToList();
        try
        {
            var response = await llm.CompleteAsync(chat, definitions, cancellationToken);
            return new AgentModelReply(response.Content, [.. response.ToolCalls.Select(c => new AgentToolCall(c.Id, c.Name, c.ArgumentsJson))], response.Model);
        }
        catch (LlmException failure)
        {
            // Whatever the provider said stays out of the run: only that no model could answer.
            throw new AgentModelUnavailableException(failure.Category.ToString());
        }
    }
}

/// <summary>Runs an agent's chosen call through the Brain's own tool pipeline: the registry, the classification, the approval gate, the audit and the runtime.</summary>
public sealed class BrainAgentExecutor(BrainService brain, BrainAgentCatalog catalog) : IAgentToolExecutor
{
    public async Task<AgentToolOutcome> ExecuteAsync(AgentToolRequest request, CancellationToken cancellationToken)
    {
        if (!catalog.Contains(request.Call.Tool))
        {
            return new AgentToolOutcome(AgentDisposition.KnownFailure, false, "{\"error\":\"That tool is not available to an agent run.\"}");
        }

        var commandId = $"agent-{request.RunRef}-{request.StepSequence}-{request.StepId[..Math.Min(6, request.StepId.Length)]}";
        var trace = new StepTrace(request.Hooks);
        var result = await brain.RunAgentToolAsync(
            commandId,
            request.Origin,
            $"Task {request.RunRef}: {request.Summary}",
            new ToolCall(request.Call.Id, request.Call.Tool, request.Call.ArgumentsJson),
            trace,
            approval => request.Hooks.ApprovalRequested?.Invoke(approval.Description) ?? Task.CompletedTask,
            approved => request.Hooks.ApprovalResolved?.Invoke(approved) ?? Task.CompletedTask,
            cancellationToken);
        // A transport limit far above any bounded tool result: only a runaway result is cut, and then it is reported as cut.
        var truncated = result.Content.Length > MaxResultCharacters;
        var content = truncated ? result.Content[..MaxResultCharacters] : result.Content;
        return new AgentToolOutcome(Map(result.Disposition), result.Success, content, result.ExecutionRef, truncated);
    }

    public const int MaxResultCharacters = 200_000;

    private static AgentDisposition Map(ExecutionDisposition disposition) => disposition switch
    {
        ExecutionDisposition.Succeeded => AgentDisposition.Succeeded,
        ExecutionDisposition.KnownFailure => AgentDisposition.KnownFailure,
        ExecutionDisposition.UnavailableBeforeExecution => AgentDisposition.UnavailableBeforeExecution,
        ExecutionDisposition.Cancelled => AgentDisposition.Cancelled,
        ExecutionDisposition.PolicyDenied => AgentDisposition.PolicyDenied,
        ExecutionDisposition.AwaitingApproval => AgentDisposition.AwaitingApproval,
        ExecutionDisposition.UnknownOutcome => AgentDisposition.UnknownOutcome,
        _ => AgentDisposition.NotApplicable,
    };

    // The pipeline tells the trace, durably and in order, when something that may change a thing is about to run and which Task was made.
    private sealed class StepTrace(AgentCallHooks hooks) : IExecutionTrace
    {
        public void ToolInvoking(string tool) => hooks.Invoking?.Invoke(tool);

        public void TaskCreated(string taskId) => hooks.TaskCreated?.Invoke(taskId);
    }
}

/// <summary>The durable execution record, as the agent runtime reads it after a restart.</summary>
public sealed class AgentFactsAdapter(IExecutionFacts facts) : IAgentFacts
{
    public AgentFact Lookup(string executionRef) => facts.Lookup(executionRef) switch
    {
        ExecutionFact.Succeeded => AgentFact.Succeeded,
        ExecutionFact.KnownFailure => AgentFact.KnownFailure,
        ExecutionFact.NotInvoked => AgentFact.NotInvoked,
        _ => AgentFact.Unknown,
    };
}

/// <summary>
/// The hidden tool through which the deterministic router (and so Desktop, Telegram, Voice and the scheduler) starts and steers agent
/// runs. It is hidden from the model: the model never starts a run on its own.
/// </summary>
public static class AgentTaskTools
{
    public const string Name = "agent_task";

    private static readonly HashSet<string> Reads = ["list", "status"];

    public static IReadOnlyList<ToolDefinition> CreateAll(Func<AgentRuntime?> runtime, Func<string?>? focusProject = null) =>
    [
        new ToolDefinition(
            Name,
            "Start, list, check, pause, resume, cancel or answer an agent task. Local routing only.",
            [
                new ToolParameter("action", "start, list, status, pause, resume, cancel or answer.", ToolParameterKind.String, true, 10),
                new ToolParameter("goal", "The task to work on (start).", ToolParameterKind.String, false, 1000),
                new ToolParameter("text", "The owner's answer (answer).", ToolParameterKind.String, false, 300),
                new ToolParameter("ref", "The task number.", ToolParameterKind.Integer, false, 0, 1, 1_000_000),
            ],
            ToolSafety.LowRiskAction,
            (args, _) => Task.FromResult(Execute(runtime(), focusProject, args)),
            args => $"Agent task: {args.GetString("action")}",
            null,
            args => Reads.Contains(args.GetString("action") ?? string.Empty) ? ToolSafety.ReadOnlySafe : ToolSafety.LowRiskAction) { HiddenFromModel = true },
    ];

    private static ToolResult Execute(AgentRuntime? runtime, Func<string?>? focusProject, ToolArguments args)
    {
        if (runtime is null)
        {
            return Say(false, "خدمة المهام غير متاحة الآن.", "Agent tasks are not available right now.");
        }

        var action = args.GetString("action") ?? string.Empty;
        if (action == "start")
        {
            var goal = args.GetString("goal") ?? string.Empty;
            var started = runtime.Start(goal, CommandOrigin.Current ?? CommandOrigin.Desktop, null, focusProject?.Invoke());
            return started.Outcome switch
            {
                StartOutcome.Started => Say(true, $"بدأت المهمة رقم {started.Run!.Ref}. بقولك لما نخلص أو نحتاج رد منك.", $"Started task {started.Run!.Ref}. I'll tell you when it needs you or when it's done."),
                StartOutcome.Existing => Say(true, $"المهمة هذي شغالة بالفعل (رقم {started.Run!.Ref}).", $"That task is already running (task {started.Run!.Ref})."),
                StartOutcome.TooManyActive => Say(false, "عندي مهام شغالة كثير. خلّص أو الغي واحدة أول.", "Too many tasks are active. Finish or cancel one first."),
                _ => Say(false, "ما فهمت المهمة. اكتبها بعد «اشتغل على».", "I didn't get the task. Say what to work on."),
            };
        }

        var reference = args.GetInt("ref");
        if (action == "list")
        {
            var active = runtime.Summaries(activeOnly: true);
            return active.Count == 0
                ? Say(true, "ما فيه مهام شغالة.", "No agent tasks are running.")
                : Say(true, string.Join(" · ", active.Select(a => $"#{a.Ref} {a.Goal} — {Describe(a, true)}")), string.Join(" · ", active.Select(a => $"#{a.Ref} {a.Goal} — {Describe(a, false)}")));
        }

        var (run, ask) = Resolve(runtime, action, reference);
        if (run is null)
        {
            return ask!;
        }

        switch (action)
        {
            case "status":
            {
                var summary = runtime.Summarize(run);
                var arabic = Describe(summary, true);
                var english = Describe(summary, false);
                if (run.Result is { } result)
                {
                    arabic += " " + result.Summary;
                    english += " " + result.Summary;
                }

                return Say(true, $"#{run.Ref}: {arabic}", $"#{run.Ref}: {english}");
            }

            case "pause":
                return runtime.Pause(run.Id) ? Say(true, $"وقفت المهمة {run.Ref}.", $"Paused task {run.Ref}.") : Say(false, "ما قدرت أوقفها.", "I couldn't pause it.");
            case "resume":
                return runtime.Resume(run.Id) ? Say(true, $"كملت المهمة {run.Ref}.", $"Resumed task {run.Ref}.") : Say(false, "المهمة هذي مش موقوفة.", "That task isn't paused.");
            case "cancel":
                return runtime.Cancel(run.Id) ? Say(true, $"ألغيت المهمة {run.Ref}.", $"Cancelled task {run.Ref}.") : Say(false, "ما قدرت ألغيها.", "I couldn't cancel it.");
            case "answer":
                return runtime.Answer(run.Id, args.GetString("text") ?? string.Empty)
                    ? Say(true, $"تمام، كملت المهمة {run.Ref}.", $"Got it, continuing task {run.Ref}.")
                    : Say(false, "ما قدرت أفهم الرد. لو سؤالي عن خطوة غير مؤكدة، قول: continue أو retry أو skip.", "I couldn't use that answer. If I asked about an uncertain step, say continue, retry or skip.");
            default:
                return Say(false, "أمر غير معروف.", "Unknown task command.");
        }
    }

    // One active run: that one. Several: never guess, ask which. A number always names its run.
    private static (AgentRun? Run, ToolResult? Ask) Resolve(AgentRuntime runtime, string action, int? reference)
    {
        if (reference is { } number)
        {
            return runtime.ByRef(number) is { } named ? (named, null) : (null, Say(false, $"ما لقيت مهمة رقم {number}.", $"There is no task {number}."));
        }

        var active = runtime.Active();
        var candidates = action switch
        {
            "pause" => active.Where(r => r.Status != RunStatus.Paused).ToList(),
            "resume" => active.Where(r => r.Status == RunStatus.Paused).ToList(),
            "answer" => active.Where(r => r.Status == RunStatus.WaitingInput).ToList(),
            _ => active.ToList(),
        };
        if (candidates.Count == 1)
        {
            return (candidates[0], null);
        }

        if (candidates.Count == 0)
        {
            if (action == "status" && runtime.Summaries(activeOnly: false, 1).FirstOrDefault() is { } last && runtime.Get(last.Id) is { } lastRun)
            {
                return (lastRun, null);
            }

            return (null, Say(false, "ما فيه مهمة تنطبق على الأمر هذا.", "No task matches that."));
        }

        var list = string.Join(" · ", candidates.Select(r => $"#{r.Ref} {(r.Goal.Length > 40 ? r.Goal[..40] : r.Goal)}"));
        return (null, Say(false, $"أي مهمة؟ {list} — قول الرقم، مثلاً «{ActionWord(action, true)} مهمة الوكيل {candidates[0].Ref}».", $"Which task? {list} — say the number, for example \"{ActionWord(action, false)} agent task {candidates[0].Ref}\"."));
    }

    private static string ActionWord(string action, bool arabic) => (action, arabic) switch
    {
        ("pause", true) => "وقف",
        ("resume", true) => "كمل",
        ("cancel", true) => "الغي",
        ("answer", true) => "جاوب",
        ("pause", false) => "pause",
        ("resume", false) => "resume",
        ("cancel", false) => "cancel",
        ("answer", false) => "answer",
        (_, true) => "شن صار في",
        _ => "status of",
    };

    private static string Describe(AgentRunSummary s, bool arabic)
    {
        var progress = $"{s.StepsDone}/{s.StepsTotal}";
        return s.Status switch
        {
            RunStatus.WaitingInput => arabic ? $"تنتظر ردك: {s.Question}" : $"waiting for your answer: {s.Question}",
            RunStatus.WaitingApproval => arabic ? $"تنتظر موافقتك ({progress})" : $"waiting for your approval ({progress})",
            RunStatus.Paused => arabic ? $"موقوفة ({progress})" : $"paused ({progress})",
            RunStatus.Completed => arabic ? "خلصت." : "finished.",
            RunStatus.Failed => arabic ? "فشلت." : "failed.",
            RunStatus.Cancelled => arabic ? "ملغاة." : "cancelled.",
            _ => arabic ? $"شغالة ({progress})" + (s.CurrentStep is null ? string.Empty : $" — {s.CurrentStep}") : $"running ({progress})" + (s.CurrentStep is null ? string.Empty : $" — {s.CurrentStep}"),
        };
    }

    private static ToolResult Say(bool ok, string arabic, string english) =>
        new(ok, JsonSerializer.Serialize(new { ok, ar = arabic, en = english }));
}
