using System.Collections.Immutable;
using Jarvis.Core.Contracts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Application.OperationWorkflows;

/// <summary>
/// Execute the protected capability of an Operation's active attempt. The invocation, attempt identity, Task, authorization, audit
/// evidence, result and timestamp are all obtained by the service from trusted ports; none can be supplied here.
/// </summary>
public sealed record ExecuteProtectedCapabilityRequest(OperationId OperationId, ActorIdentity Actor, PrincipalId InitiatingPrincipal)
    : OperationWorkflowRequest(Actor, InitiatingPrincipal);

/// <summary>The state of the Audit Intent recorded for a protected execution try.</summary>
public enum CapabilityAuditStatus
{
    /// <summary>Completion evidence was durably recorded.</summary>
    Closed,

    /// <summary>Completion evidence could not be recorded; an Audit Gap Incident was.</summary>
    GapRecorded,

    /// <summary>Completion evidence and the Audit Gap Incident both could not be recorded. Critical.</summary>
    GapUnrecorded,
}

/// <summary>What an applied execution result rests on.</summary>
public enum ExecutionBasis
{
    /// <summary>The Runtime returned an authoritative outcome with its evidence.</summary>
    RuntimeOutcome,

    /// <summary>
    /// The Runtime faulted or was cancelled after being invoked, so whether an effect occurred is uncertain. The result is the
    /// Core Unknown Outcome, and there is no execution evidence.
    /// </summary>
    RuntimeFaultEffectUncertain,
}

/// <summary>
/// The explicit outcome of a protected capability execution. Audit status, execution outcome, domain completion and event
/// publication are reported independently. Expected outcomes are results, never exceptions.
/// </summary>
public abstract record ProtectedExecutionResult
{
    private protected ProtectedExecutionResult()
    {
    }

    /// <summary>
    /// Whether the durable Audit Intent was closed, or null when no Audit Intent was ever recorded. A gap never discards an
    /// execution outcome.
    /// </summary>
    public CapabilityAuditStatus? Audit { get; init; }

    public sealed record OperationNotFound(OperationId OperationId) : ProtectedExecutionResult;

    public sealed record TaskNotFound(TaskId TaskId) : ProtectedExecutionResult;

    /// <summary>The Task is not RUNNING, so no new protected side effect is dispatched.</summary>
    public sealed record TaskNotRunning(TaskState State) : ProtectedExecutionResult;

    public sealed record InconsistentTaskOperation(ImmutableArray<OperationViolation> Violations) : ProtectedExecutionResult;

    public sealed record NoActiveAttempt : ProtectedExecutionResult;

    /// <summary>The Operation has no protected capability invocation. Nothing was recorded or executed.</summary>
    public sealed record CapabilityNotConfigured : ProtectedExecutionResult;

    public sealed record CapabilityIntentUnavailable : ProtectedExecutionResult;

    /// <summary>No durable Audit Intent could be recorded, so no Policy decision was sought and no Runtime call was made.</summary>
    public sealed record AuditUnavailableBeforeExecution : ProtectedExecutionResult;

    /// <summary>Policy could not decide. No side effect occurred, and the Operation Attempt is still active.</summary>
    public sealed record PolicyUnavailable : ProtectedExecutionResult;

    /// <summary>
    /// Policy definitively denied. No side effect occurred. The attempt was completed as a Policy failure through the shared
    /// completion; <see cref="Completion"/> is that domain result.
    /// </summary>
    public sealed record PolicyDenied(OperationWorkflowResult Completion) : ProtectedExecutionResult;

    /// <summary>The Runtime guaranteed no side effect was dispatched. The Operation Attempt is still active.</summary>
    public sealed record RuntimeUnavailableBeforeExecution : ProtectedExecutionResult;

    /// <summary>
    /// The Runtime returned an authoritative outcome and the domain completion was persisted. <see cref="Completion"/> is the
    /// shared completion result (including its own event publication outcome).
    /// </summary>
    public sealed record Executed(ExecutionResult Execution, EvidenceReference? ExecutionEvidence, OperationWorkflowResult Completion) : ProtectedExecutionResult
    {
        public ExecutionBasis Basis { get; init; } = ExecutionBasis.RuntimeOutcome;
    }

    /// <summary>
    /// The Runtime returned an authoritative outcome, but persisting its completion conflicted or was refused. The side effect is
    /// NOT repeated and nothing is retried here; the outcome is recoverable through the result port and the ordinary completion
    /// workflow. <see cref="Reason"/> says why persistence did not happen.
    /// </summary>
    public sealed record ExecutedCompletionPending(ExecutionResult Execution, EvidenceReference? ExecutionEvidence, OperationWorkflowResult Reason) : ProtectedExecutionResult
    {
        public ExecutionBasis Basis { get; init; } = ExecutionBasis.RuntimeOutcome;
    }
}
