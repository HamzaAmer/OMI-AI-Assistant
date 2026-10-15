namespace Jarvis.Brain;

/// <summary>
/// How certain an execution is, as STRUCTURED state from the execution path (never read from reply text). It is the authoritative
/// answer to "did it happen?" for a caller that must not guess, such as the scheduler.
/// </summary>
public enum ExecutionDisposition
{
    /// <summary>Nothing was executed (a plain answer), or the path does not report one.</summary>
    NotApplicable = 0,

    /// <summary>Confirmed success.</summary>
    Succeeded,

    /// <summary>Known, confirmed failure: it did not happen (or did not complete) and that is certain.</summary>
    KnownFailure,

    /// <summary>It was known not to have been invoked (the runtime, policy engine or audit trail was unavailable first).</summary>
    UnavailableBeforeExecution,

    Cancelled,

    /// <summary>Policy or the owner refused. Known and terminal for this request.</summary>
    PolicyDenied,

    AwaitingApproval,

    /// <summary>The effect may or may not have happened. Never replayed automatically.</summary>
    UnknownOutcome,
}

/// <summary>The structured result of the execution a command performed, with the durable reference to look it up again.</summary>
public sealed record ExecutionOutcome(ExecutionDisposition Disposition, string? ExecutionRef = null)
{
    public static ExecutionOutcome None { get; } = new(ExecutionDisposition.NotApplicable);

    /// <summary>The more severe of two outcomes (several tool calls in one command): uncertainty always wins, success is the weakest.</summary>
    public static ExecutionOutcome Worst(ExecutionOutcome a, ExecutionOutcome b) => Rank(b.Disposition) > Rank(a.Disposition) ? b : a;

    private static int Rank(ExecutionDisposition d) => d switch
    {
        ExecutionDisposition.NotApplicable => 0,
        ExecutionDisposition.Succeeded => 1,
        ExecutionDisposition.KnownFailure => 2,
        ExecutionDisposition.UnavailableBeforeExecution => 3,
        ExecutionDisposition.Cancelled => 4,
        ExecutionDisposition.PolicyDenied => 5,
        ExecutionDisposition.AwaitingApproval => 6,
        _ => 7,
    };
}

/// <summary>
/// Told, durably and in order, what an execution is about to do: that a non-read-only tool is being invoked, and which Task it created.
/// The scheduler persists these before the effect, so a crash can be classified from facts rather than guessed.
/// </summary>
public interface IExecutionTrace
{
    /// <summary>A tool that may change something is about to run (called before the effect).</summary>
    void ToolInvoking(string tool);

    /// <summary>The Application Task of a protected action was created (called before its capability is invoked).</summary>
    void TaskCreated(string taskId);
}

/// <summary>The trace of the command being run, carried with its asynchronous flow.</summary>
public static class ExecutionTrace
{
    private static readonly AsyncLocal<IExecutionTrace?> Value = new();

    public static IExecutionTrace? Current => Value.Value;

    public static IDisposable Begin(IExecutionTrace trace)
    {
        var previous = Value.Value;
        Value.Value = trace;
        return new Scope(previous);
    }

    private sealed class Scope(IExecutionTrace? previous) : IDisposable
    {
        public void Dispose() => Value.Value = previous;
    }
}

/// <summary>What the durable execution record says about one Task, for recovery after a restart.</summary>
public enum ExecutionFact
{
    /// <summary>The Task exists but no attempt was ever begun: the capability was not invoked.</summary>
    NotInvoked,

    Succeeded,

    KnownFailure,

    /// <summary>An attempt began and has no recorded result, or its recorded result is unknown.</summary>
    UnknownOutcome,
}

/// <summary>Looks up the durable execution record of a Task (the execution journal). Authoritative over any cached occurrence status.</summary>
public interface IExecutionFacts
{
    ExecutionFact Lookup(string taskId);
}