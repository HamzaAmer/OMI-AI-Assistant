using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>Durable evidence, recorded before any Policy call or Runtime call, that a specific protected execution try is about to be attempted.</summary>
public sealed record CapabilityAuditIntent(
    TaskId TaskId,
    OperationId OperationId,
    OperationAttemptId AttemptId,
    CapabilityInvocationReference Invocation,
    ActorIdentity Actor,
    PrincipalId InitiatingPrincipal,
    Timestamp At);

/// <summary>How a protected execution try ended, for its completion evidence.</summary>
public enum CapabilityAuditOutcome
{
    /// <summary>The Runtime returned an authoritative result (see the result in the completion).</summary>
    Executed,
    PolicyDenied,
    PolicyUnavailable,
    RuntimeUnavailableBeforeExecution,

    /// <summary>The Runtime faulted instead of answering, so whether an effect occurred is unknown. The exception is not reinterpreted.</summary>
    RuntimeFaultedEffectUncertain,
}

/// <summary>Durable evidence, recorded after the outcome is known, that closes a <see cref="CapabilityAuditIntent"/>.</summary>
public sealed record CapabilityAuditCompletion(
    EvidenceReference Intent,
    TaskId TaskId,
    OperationId OperationId,
    OperationAttemptId AttemptId,
    CapabilityInvocationReference Invocation,
    CapabilityAuditOutcome Outcome,
    ExecutionResult? Result,
    EvidenceReference? ExecutionEvidence,
    Timestamp At);

/// <summary>A record that a durable Audit Intent could not be closed with completion evidence. The execution outcome is never discarded.</summary>
public sealed record CapabilityAuditGapIncident(
    EvidenceReference Intent,
    TaskId TaskId,
    OperationId OperationId,
    OperationAttemptId AttemptId,
    CapabilityInvocationReference Invocation,
    Timestamp At);

/// <summary>
/// Audit Port for protected capability execution. Separate from the Task control audit contracts, which are unchanged. Each method
/// returns only once the evidence is durable, or says it could not be. It stores nothing itself and chooses no store or format.
/// There is no emergency bypass.
/// </summary>
public interface ICapabilityAuditPort
{
    Task<AuditIntentResult> RecordIntentAsync(CapabilityAuditIntent intent, CancellationToken cancellationToken = default);

    Task<AuditRecordResult> RecordCompletionAsync(CapabilityAuditCompletion completion, CancellationToken cancellationToken = default);

    Task<AuditRecordResult> RecordGapIncidentAsync(CapabilityAuditGapIncident incident, CancellationToken cancellationToken = default);
}
