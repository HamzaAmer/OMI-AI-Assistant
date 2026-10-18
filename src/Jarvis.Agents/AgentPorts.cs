using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jarvis.Agents;

/// <summary>A group of capabilities the planner may name. The planner sees ids and one-line descriptions only, never schemas.</summary>
public sealed record AgentFamily(string Id, string Description);

public sealed record AgentToolSpec(string Name, string Description, string SchemaJson);

/// <summary>
/// The capabilities an agent run may use, as the composition root defines them. Provider-neutral: it names families and tools and
/// carries no execution. A tool that is not in a family here cannot be planned or called.
/// </summary>
public interface IAgentCatalog
{
    IReadOnlyList<AgentFamily> Families { get; }

    /// <summary>The tools of one family (empty for an unknown id), within the schema budget.</summary>
    IReadOnlyList<AgentToolSpec> ToolsOf(string familyId);
}

public sealed record AgentMessage(string Role, string Text);

/// <summary>A model's answer: text, tool calls, or both.</summary>
public sealed record AgentModelReply(string? Text, IReadOnlyList<AgentToolCall> Calls, string? Model = null);

/// <summary>The model could not be reached (no provider answered, quota used up). The run pauses; it does not spin.</summary>
public sealed class AgentModelUnavailableException(string reason) : Exception(reason);

/// <summary>
/// The language-model port of the agent runtime. The implementation applies the provider policy, the bounded request builders and
/// the free-only rules; the runtime only says why it is asking.
/// </summary>
public interface IAgentModel
{
    Task<AgentModelReply> CompleteAsync(
        AgentRequestMode mode, IReadOnlyList<AgentMessage> messages, IReadOnlyList<AgentToolSpec> tools, CancellationToken cancellationToken);
}

/// <summary>What the capability runtime tells the agent while one call runs, in order, so the run is persisted before each consequential moment.</summary>
public sealed class AgentCallHooks
{
    /// <summary>Called before the owner is asked: the run must already be saved as waiting for approval.</summary>
    public Func<string, Task>? ApprovalRequested { get; init; }

    public Func<bool, Task>? ApprovalResolved { get; init; }

    /// <summary>A tool that may change something is about to be invoked (before the effect).</summary>
    public Action<string>? Invoking { get; init; }

    /// <summary>The durable Task of a protected action was created.</summary>
    public Action<string>? TaskCreated { get; init; }
}

public sealed record AgentToolRequest(
    string RunId, int RunRef, string StepId, int StepSequence, string Origin, string Summary, AgentToolCall Call, AgentCallHooks Hooks);

/// <param name="Truncated">True when the transport had to cut the result before it reached the agent (it is then never COMPLETE).</param>
public sealed record AgentToolOutcome(AgentDisposition Disposition, bool Success, string Content, string? ExecutionRef = null, bool Truncated = false);

/// <summary>
/// Runs ONE tool call through the existing capability pipeline (registry, classification, approval, audit, runtime). The agent never
/// executes anything itself: it chooses the call and this port performs it.
/// </summary>
public interface IAgentToolExecutor
{
    Task<AgentToolOutcome> ExecuteAsync(AgentToolRequest request, CancellationToken cancellationToken);
}

/// <summary>The durable execution record, consulted after a restart before an uncertain step is trusted either way.</summary>
public interface IAgentFacts
{
    AgentFact Lookup(string executionRef);
}

/// <summary>Durable storage of agent runs. Every write is atomic and guarded by the run's version.</summary>
public interface IAgentRunStore
{
    AgentRun? Get(string id);

    AgentRun? ByRef(int reference);

    AgentRun? FindByKey(string idempotencyKey);

    /// <summary>The newest runs first, at most <paramref name="limit"/>. With <paramref name="activeOnly"/>, only runs that are not finished.</summary>
    IReadOnlyList<AgentRun> List(bool activeOnly, int limit = 50);

    int NextRef();

    /// <summary>Inserts a new run, or returns false if its idempotency key already exists.</summary>
    bool Insert(AgentRun run);

    /// <summary>Writes the run (and its steps) if, and only if, the stored version is <paramref name="expectedVersion"/>; the run's version becomes expectedVersion + 1.</summary>
    bool Update(AgentRun run, int expectedVersion);

    void AddEvent(string runId, string? stepId, DateTimeOffset timeUtc, AgentEventKind kind, string data);

    IReadOnlyList<AgentEvent> Events(string runId, int limit = 50);
}

/// <summary>The in-memory store (tests). Same semantics as the durable one: copies in, copies out, compare-and-set on the version.</summary>
public sealed class InMemoryAgentRunStore : IAgentRunStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _runs = [];
    private readonly List<AgentEvent> _events = [];
    private int _ref;

    public static string Serialize(AgentRun run) => JsonSerializer.Serialize(run, Json);

    public static AgentRun Deserialize(string json) => JsonSerializer.Deserialize<AgentRun>(json, Json)!;

    public AgentRun? Get(string id)
    {
        lock (_gate)
        {
            return _runs.TryGetValue(id, out var json) ? Deserialize(json) : null;
        }
    }

    public AgentRun? ByRef(int reference)
    {
        lock (_gate)
        {
            return _runs.Values.Select(Deserialize).FirstOrDefault(r => r.Ref == reference);
        }
    }

    public AgentRun? FindByKey(string idempotencyKey)
    {
        lock (_gate)
        {
            return _runs.Values.Select(Deserialize).FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
        }
    }

    public IReadOnlyList<AgentRun> List(bool activeOnly, int limit = 50)
    {
        lock (_gate)
        {
            return [.. _runs.Values.Select(Deserialize).Where(r => !activeOnly || r.IsActive).OrderByDescending(r => r.UpdatedUtc).Take(limit)];
        }
    }

    public int NextRef()
    {
        lock (_gate)
        {
            return ++_ref;
        }
    }

    public bool Insert(AgentRun run)
    {
        lock (_gate)
        {
            if (_runs.ContainsKey(run.Id) || run.IdempotencyKey is not null && _runs.Values.Select(Deserialize).Any(r => r.IdempotencyKey == run.IdempotencyKey))
            {
                return false;
            }

            _runs[run.Id] = Serialize(run);
            return true;
        }
    }

    public bool Update(AgentRun run, int expectedVersion)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(run.Id, out var stored) || Deserialize(stored).Version != expectedVersion)
            {
                return false;
            }

            run.Version = expectedVersion + 1;
            _runs[run.Id] = Serialize(run);
            return true;
        }
    }

    public void AddEvent(string runId, string? stepId, DateTimeOffset timeUtc, AgentEventKind kind, string data)
    {
        lock (_gate)
        {
            _events.Add(new AgentEvent(_events.Count + 1, runId, stepId, timeUtc, kind, data));
        }
    }

    public IReadOnlyList<AgentEvent> Events(string runId, int limit = 50)
    {
        lock (_gate)
        {
            return [.. _events.Where(e => e.RunId == runId).TakeLast(limit)];
        }
    }
}
