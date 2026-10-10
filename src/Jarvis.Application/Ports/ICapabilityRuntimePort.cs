using Jarvis.Core.Contracts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>One protected capability execution try, with everything the Runtime needs to enforce and to deduplicate.</summary>
public sealed record CapabilityExecutionRequest(
    TaskId TaskId,
    OperationId OperationId,
    OperationAttemptId AttemptId,
    CapabilityInvocationReference Invocation,
    ActorIdentity Actor,
    PrincipalId InitiatingPrincipal,
    EvidenceReference Authorization,
    EvidenceReference AuditIntent);

/// <summary>The Capability Runtime's answer. Exactly two semantic categories.</summary>
public abstract record CapabilityExecutionResult
{
    private protected CapabilityExecutionResult()
    {
    }

    /// <summary>
    /// The authoritative Core Execution Result and the evidence it rests on. The Runtime owns the classification (success,
    /// transient, policy, unknown outcome or permanent); the application never reclassifies it.
    /// </summary>
    public sealed record Outcome(ExecutionResult Result, EvidenceReference ExecutionEvidence) : CapabilityExecutionResult;

    /// <summary>
    /// Valid ONLY when the Runtime can guarantee that no protected external side effect was dispatched. If it cannot prove whether
    /// an effect occurred it must return an <see cref="Outcome"/> classified Unknown Outcome instead. The application treats an
    /// exception from the Runtime as neither of these and never as "nothing happened".
    /// </summary>
    public sealed record UnavailableBeforeExecution : CapabilityExecutionResult;
}

/// <summary>
/// The application's boundary to the trusted Capability Runtime, the Policy Enforcement Point and final protected-execution
/// enforcement boundary. It performs the side effect; the application never does.
///
/// Execution identity: <see cref="CapabilityExecutionRequest.AttemptId"/> is the stable execution and deduplication identity of one
/// concrete try. Calling the Runtime again for the same attempt must NEVER blindly issue a second logical side effect: it must
/// return the already known durable outcome, report that execution is still pending where it supports that internally, or return
/// an Unknown Outcome when the previous effect cannot be determined. This does not claim exactly-once execution.
///
/// Recoverability: before returning an <see cref="CapabilityExecutionResult.Outcome"/> the Runtime must have made its result and
/// evidence durable enough that <see cref="IOperationAttemptResultPort"/> can later recover the same authoritative result for the
/// same Task, Operation and attempt, if the application crashes or its persistence conflicts after the side effect. This is a
/// semantic contract only: no database, journal, broker or transaction technology is chosen.
/// </summary>
public interface ICapabilityRuntimePort
{
    Task<CapabilityExecutionResult> ExecuteAsync(CapabilityExecutionRequest request, CancellationToken cancellationToken = default);
}
