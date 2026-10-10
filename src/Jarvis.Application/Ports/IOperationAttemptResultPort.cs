using Jarvis.Core.Failure;
using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>What is known about the result of an active Operation Attempt.</summary>
public abstract record OperationAttemptResult
{
    private protected OperationAttemptResult()
    {
    }

    /// <summary>
    /// The authoritative Execution Result and the evidence it rests on. The application supplies the result to Core unchanged;
    /// the evidence is the real reason a Task change caused by it (if any) happens.
    /// </summary>
    public sealed record Available(ExecutionResult Result, EvidenceReference Evidence) : OperationAttemptResult;

    /// <summary>The attempt has not finished, or its outcome is not yet known.</summary>
    public sealed record NotReady : OperationAttemptResult;

    /// <summary>The result could not be determined. Nothing is changed.</summary>
    public sealed record Unavailable : OperationAttemptResult;
}

/// <summary>
/// Reports what happened to the currently active Operation Attempt. It only reports: it executes no capability. Callers of the
/// application cannot supply a result or its evidence. No Capability Runtime, transport or protocol is assumed.
/// </summary>
public interface IOperationAttemptResultPort
{
    Task<OperationAttemptResult> GetResultAsync(
        TaskId taskId, OperationId operationId, OperationAttemptId attemptId, CancellationToken cancellationToken = default);
}
