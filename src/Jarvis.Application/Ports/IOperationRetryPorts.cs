using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>Whether repeating a transiently failed Operation Attempt is safe.</summary>
public abstract record RetrySafetyResult
{
    private protected RetrySafetyResult()
    {
    }

    /// <summary>Repeating is safe. The evidence is the only safe-retry evidence Core accepts.</summary>
    public sealed record Safe(EvidenceReference Evidence) : RetrySafetyResult;

    public sealed record Unsafe : RetrySafetyResult;

    public sealed record Unavailable : RetrySafetyResult;
}

/// <summary>
/// The only source of safe-retry evidence, for a TRANSIENT failure. It cannot authorize a Policy retry. No implementation yet.
/// </summary>
public interface IOperationRetrySafetyPort
{
    Task<RetrySafetyResult> AssessAsync(TaskId taskId, OperationId operationId, OperationAttemptId failedAttemptId, CancellationToken cancellationToken = default);
}

/// <summary>Whether policy now permits repeating an Operation Attempt that failed on policy.</summary>
public abstract record RetryPolicyResult
{
    private protected RetryPolicyResult()
    {
    }

    /// <summary>Policy permits a retry. The evidence is the only policy-retry eligibility evidence Core accepts.</summary>
    public sealed record Eligible(EvidenceReference Evidence) : RetryPolicyResult;

    public sealed record Denied : RetryPolicyResult;

    public sealed record Unavailable : RetryPolicyResult;
}

/// <summary>
/// The only source of policy-retry eligibility evidence, for a POLICY failure. It cannot authorize a Transient retry.
/// No implementation yet.
/// </summary>
public interface IOperationRetryPolicyPort
{
    Task<RetryPolicyResult> EvaluateAsync(TaskId taskId, OperationId operationId, OperationAttemptId failedAttemptId, CancellationToken cancellationToken = default);
}
