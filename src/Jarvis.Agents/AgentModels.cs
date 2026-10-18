namespace Jarvis.Agents;

/// <summary>Where an agent run is in its life. Terminal runs (Completed, Failed, Cancelled) never move again.</summary>
public enum RunStatus
{
    Created,
    Planning,
    Running,
    WaitingApproval,
    WaitingInput,
    Paused,
    Completed,
    Failed,
    Cancelled,
}

public enum StepStatus
{
    Pending,
    Ready,
    Running,
    WaitingApproval,
    WaitingInput,
    Succeeded,
    Failed,
    Skipped,
    Cancelled,

    /// <summary>A step that may have changed something and whose result is not known. Never replayed automatically.</summary>
    Uncertain,
}

/// <summary>What the capability runtime reports about one execution, as structured state (never read from text). Mirrors the execution path's own vocabulary.</summary>
public enum AgentDisposition
{
    NotApplicable,
    Succeeded,
    KnownFailure,
    UnavailableBeforeExecution,
    Cancelled,
    PolicyDenied,
    AwaitingApproval,
    UnknownOutcome,
}

/// <summary>What the durable execution record says about a Task (recovery after a restart).</summary>
public enum AgentFact
{
    NotInvoked,
    Succeeded,
    KnownFailure,
    Unknown,
}

/// <summary>Why a model is being asked. Lets a provider policy and the diagnostics tell the requests apart.</summary>
public enum AgentRequestMode
{
    Plan,
    ToolSelect,
    Replan,
    SummarizeObservation,
    Finalize,
}

/// <summary>A pause or cancel that was asked for and is applied between steps (or at once if nothing is running).</summary>
public enum ControlRequest
{
    None,
    Pause,
    Cancel,
}

public enum AgentEventKind
{
    RunCreated,
    PlanCreated,
    StepStarted,
    StepSucceeded,
    StepFailed,
    StepUncertain,
    ApprovalRequested,
    ApprovalGranted,
    ApprovalDenied,
    WaitingInput,
    Paused,
    Resumed,
    Replanned,
    Recovered,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>One concrete tool call chosen for a step. The id is stable, so the approval and the execution refer to exactly this call.</summary>
public sealed record AgentToolCall(string Id, string Tool, string ArgumentsJson);

/// <summary>The hard limits of one run. Everything the runtime may spend is bounded here.</summary>
public sealed record AgentLimits
{
    /// <summary>The most steps the first plan may have. Larger goals are decomposed by re-planning, never by a 50-step plan.</summary>
    public int MaxInitialSteps { get; init; } = 10;

    /// <summary>The most steps a run may have in total, across re-plans.</summary>
    public int MaxTotalSteps { get; init; } = 16;

    public int MaxReplans { get; init; } = 3;

    public int MaxModelTurns { get; init; } = 30;

    public int MaxToolCalls { get; init; } = 20;

    /// <summary>The most characters one observation may carry back to the model.</summary>
    public int MaxObservationChars { get; init; } = 2400;

    /// <summary>The most list entries one observation shows (the rest are counted, never silently dropped).</summary>
    public int MaxListItems { get; init; } = 25;

    /// <summary>The most characters of an observation any later model turn receives for one step.</summary>
    public int MaxDigestChars { get; init; } = 1800;

    /// <summary>The most attempts of one step (a step is retried only when nothing was invoked).</summary>
    public int MaxStepAttempts { get; init; } = 2;

    /// <summary>The most runs that are not finished (running, waiting or paused) at one time.</summary>
    public int MaxActiveRuns { get; init; } = 4;

    /// <summary>The most runs that work at the same moment. The rest wait for a slot.</summary>
    public int MaxConcurrentDrives { get; init; } = 2;

    /// <summary>The same tool with the same arguments may be chosen this many times in one run before the run stops.</summary>
    public int MaxRepeatedCalls { get; init; } = 2;
}

public sealed class AgentStep
{
    public required string Id { get; init; }

    public required int Sequence { get; init; }

    public required string Description { get; set; }

    /// <summary>The capability family this step works in, or null for a step that only reasons over earlier observations.</summary>
    public string? Family { get; init; }

    public StepStatus Status { get; set; } = StepStatus.Pending;

    public int Attempts { get; set; }

    public DateTimeOffset? StartedUtc { get; set; }

    public DateTimeOffset? CompletedUtc { get; set; }

    /// <summary>The bounded result of the step as the model will see it. Never raw tool output.</summary>
    public string? Observation { get; set; }

    /// <summary>Whether <see cref="Observation"/> holds everything the tool found. An exhaustive claim needs COMPLETE.</summary>
    public ObservationCompleteness ObservationCompleteness { get; set; }

    /// <summary>How many entries the observation shows, and how many exist when the tool said (for a list).</summary>
    public int? ObservationShown { get; set; }

    public int? ObservationTotal { get; set; }

    public int? ObservationOmitted { get; set; }

    /// <summary>The ordering the call asked for (for example size_desc), so a ranked observation is read as ranked.</summary>
    public string? ObservationOrderedBy { get; set; }

    /// <summary>The call chosen for this step; kept so an approval and a retry refer to exactly the same call.</summary>
    public AgentToolCall? Call { get; set; }

    public string? ExecutionRef { get; set; }

    public AgentDisposition Disposition { get; set; }

    public string? FailureCategory { get; set; }

    /// <summary>True once a tool that may change something was invoked for this step: from here on a crash leaves the outcome uncertain.</summary>
    public bool Invoked { get; set; }

    /// <summary>The plan this step belongs to (1 for the first plan). A re-plan supersedes the unfinished steps of the earlier ones.</summary>
    public int Generation { get; init; } = 1;
}

public sealed class AgentRunResult
{
    public bool Succeeded { get; set; }

    public string Summary { get; set; } = string.Empty;

    public List<string> Outputs { get; set; } = [];

    public List<string> Skipped { get; set; } = [];

    public List<string> Artifacts { get; set; } = [];

    public List<string> FollowUps { get; set; } = [];

    /// <summary>True when the summary rests on observations that were partial (a subset of what exists).</summary>
    public bool BasedOnPartialData { get; set; }
}

public sealed class AgentRun
{
    public required string Id { get; init; }

    /// <summary>A short number the owner can say ("task 3").</summary>
    public int Ref { get; init; }

    public required string Goal { get; init; }

    public required string Origin { get; init; }

    /// <summary>Makes starting the same request twice (a replayed message, a retry) the same run.</summary>
    public string? IdempotencyKey { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public RunStatus Status { get; set; } = RunStatus.Created;

    /// <summary>Optimistic concurrency: a writer that read an older version is refused.</summary>
    public int Version { get; set; }

    public int CurrentStep { get; set; }

    public string? Objective { get; set; }

    public string? CompletionCriteria { get; set; }

    public List<string> Assumptions { get; set; } = [];

    public string? LinkedProject { get; set; }

    public ControlRequest Control { get; set; }

    /// <summary>What the run was doing when it was paused, so a resume continues from there.</summary>
    public RunStatus? PausedFrom { get; set; }

    /// <summary>The one question waiting for the owner, if the run is in WaitingInput.</summary>
    public string? Question { get; set; }

    /// <summary>Why the run is paused or stopped, in a sentence (no provider text).</summary>
    public string? Reason { get; set; }

    /// <summary>The owner's answers and corrections, newest last, bounded.</summary>
    public List<string> Notes { get; set; } = [];

    public bool NeedsPlan { get; set; } = true;

    public string? ReplanReason { get; set; }

    public int PlanGeneration { get; set; }

    public int ModelTurns { get; set; }

    public int ToolCalls { get; set; }

    public int Replans { get; set; }

    /// <summary>Fingerprints of the tool calls already chosen (bounded), for loop detection.</summary>
    public List<string> CallFingerprints { get; set; } = [];

    public List<string> ObservationHashes { get; set; } = [];

    public AgentRunResult? Result { get; set; }

    public string? FailureSummary { get; set; }

    public List<AgentStep> Steps { get; set; } = [];

    public bool IsTerminal => Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Cancelled;

    public bool IsActive => !IsTerminal;
}

/// <summary>One compact, structured entry of a run's journal. Never a prompt, a transcript or raw tool output.</summary>
public sealed record AgentEvent(long Sequence, string RunId, string? StepId, DateTimeOffset TimeUtc, AgentEventKind Kind, string Data);

/// <summary>What a client shows about a run (the Desktop list, a Telegram status line).</summary>
public sealed record AgentRunSummary(
    string Id,
    int Ref,
    string Goal,
    RunStatus Status,
    string Origin,
    int StepsDone,
    int StepsTotal,
    string? CurrentStep,
    string? Question,
    string? LastEvent,
    string? Result);

/// <summary>Something the owner should be told about a run: it needs an answer, it is paused, or it finished.</summary>
public sealed record AgentNotice(string RunId, int Ref, string Origin, RunStatus Status, string Text);
