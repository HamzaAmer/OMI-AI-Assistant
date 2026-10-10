using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Application.OperationWorkflows;

/// <summary>
/// Executes the protected capability of an Operation's active attempt. Order: resolve the invocation, record a durable Audit Intent
/// (no intent, no Policy call and no Runtime call), ask the capability PDP, and only on an explicit ALLOW call the Capability
/// Runtime (the PEP) with the exact invocation, authorization and intent. Every durable intent is then closed with completion
/// evidence, or with a gap incident if that fails; an audit failure never discards the execution outcome. The authoritative result is
/// applied through the same shared completion coordinator the result-port workflow uses. If that persistence conflicts, the
/// Runtime is never called again and nothing is retried: the outcome stays recoverable through the result port. The application
/// never performs the side effect, never reclassifies the Runtime's result and never mints another attempt identity. A Runtime
/// exception or cancellation after the call is never read as "nothing happened": only UnavailableBeforeExecution proves that. It becomes
/// Core Unknown Outcome (no execution evidence, no exception details) and takes the same shared completion path, run to completion
/// even if the caller cancelled.
/// </summary>
public sealed class ProtectedCapabilityExecutionService
{
    private readonly ITaskRepository _tasks;
    private readonly IOperationRepository _operations;
    private readonly IOperationCapabilityIntentPort _intents;
    private readonly ICapabilityAuditPort _audit;
    private readonly ICapabilityPolicyDecisionPort _policy;
    private readonly ICapabilityRuntimePort _runtime;
    private readonly IClock _clock;
    private readonly OperationCompletionCoordinator _completion;

    public ProtectedCapabilityExecutionService(
        ITaskRepository tasks,
        IOperationRepository operations,
        IOperationTaskCommitPort commit,
        IOperationCapabilityIntentPort intents,
        ICapabilityAuditPort audit,
        ICapabilityPolicyDecisionPort policy,
        ICapabilityRuntimePort runtime,
        IClock clock,
        IIdentityGenerator identities,
        EventPublicationCoordinator events,
        EnvironmentReference environment)
    {
        _tasks = tasks;
        _operations = operations;
        _intents = intents;
        _audit = audit;
        _policy = policy;
        _runtime = runtime;
        _clock = clock;
        _completion = new OperationCompletionCoordinator(operations, commit, clock, identities, events, environment);
    }

    public async Task<ProtectedExecutionResult> ExecuteProtectedCapabilityAsync(
        ExecuteProtectedCapabilityRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await _operations.LoadAsync(request.OperationId, cancellationToken) is not OperationLoaded operation)
        {
            return new ProtectedExecutionResult.OperationNotFound(request.OperationId);
        }

        var taskId = operation.Operation.TaskId;
        if (await _tasks.LoadAsync(taskId, cancellationToken) is not TaskLoaded task)
        {
            return new ProtectedExecutionResult.TaskNotFound(taskId);
        }

        var inconsistent = OperationTaskConsistency.Validate(operation.Operation, task.Snapshot);
        if (inconsistent.Count > 0)
        {
            return new ProtectedExecutionResult.InconsistentTaskOperation([.. inconsistent]);
        }

        if (operation.Operation.ActiveAttempt is not { } active)
        {
            return new ProtectedExecutionResult.NoActiveAttempt();
        }

        // A new protected side effect is never dispatched on behalf of a Task that is not RUNNING.
        if (!ReferenceEquals(task.Snapshot.State, TaskState.Running))
        {
            return new ProtectedExecutionResult.TaskNotRunning(task.Snapshot.State);
        }

        var operationId = operation.Operation.Id;
        var resolved = await _intents.ResolveAsync(taskId, operationId, cancellationToken);
        if (resolved is not CapabilityIntentResult.Resolved invocationResult)
        {
            return resolved is CapabilityIntentResult.NotConfigured
                ? new ProtectedExecutionResult.CapabilityNotConfigured()
                : new ProtectedExecutionResult.CapabilityIntentUnavailable();
        }

        var invocation = invocationResult.Invocation;

        // No durable Audit Intent, no Policy call that could lead to execution, no Runtime call.
        var intent = await _audit.RecordIntentAsync(
            new CapabilityAuditIntent(taskId, operationId, active.Id, invocation, request.Actor, request.InitiatingPrincipal, _clock.Now()),
            cancellationToken);
        if (intent is not AuditIntentResult.Recorded recorded)
        {
            return new ProtectedExecutionResult.AuditUnavailableBeforeExecution();
        }

        var intentRef = recorded.Reference;
        Task<CapabilityAuditStatus> Close(
            CapabilityAuditOutcome outcome, ExecutionResult? result, EvidenceReference? evidence, CancellationToken token) =>
            RecordClosure(intentRef, taskId, operationId, active.Id, invocation, outcome, result, evidence, token);

        // A Policy Engine that cannot answer (or throws) creates no authority; nothing has been dispatched yet. Cancellation here is
        // an ordinary cancellation, but the durable intent is still closed first.
        CapabilityPolicyDecision decision;
        try
        {
            decision = await _policy.DecideAsync(
                new CapabilityPolicyRequest(taskId, operationId, active.Id, invocation, request.Actor, request.InitiatingPrincipal, intentRef),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Close(CapabilityAuditOutcome.PolicyUnavailable, null, null, CancellationToken.None);
            throw;
        }
        catch (Exception)
        {
            decision = new CapabilityPolicyDecision.Unavailable();
        }

        if (decision is not CapabilityPolicyDecision.Allow allow)
        {
            if (decision is CapabilityPolicyDecision.Deny)
            {
                // A definitive denial is a Core Policy failure with no external effect; the attempt is completed through the
                // shared completion, like any known outcome.
                var denied = ExecutionResult.Classified(FailureClass.PolicyFailure);
                var deniedAudit = await Close(CapabilityAuditOutcome.PolicyDenied, denied, null, cancellationToken);
                var completion = await _completion.CompleteAsync(request, operation, task, active, denied, null, cancellationToken);
                return new ProtectedExecutionResult.PolicyDenied(completion) { Audit = deniedAudit };
            }

            return new ProtectedExecutionResult.PolicyUnavailable
            {
                Audit = await Close(CapabilityAuditOutcome.PolicyUnavailable, null, null, cancellationToken),
            };
        }

        // The Runtime is the final enforcement point. From here on an exception or a cancellation is NOT proof that nothing happened:
        // only the explicit UnavailableBeforeExecution result is. Everything after the call therefore runs to completion with
        // CancellationToken.None, so the outcome (or the uncertainty) can always be recorded.
        CapabilityExecutionResult executed;
        try
        {
            executed = await _runtime.ExecuteAsync(
                new CapabilityExecutionRequest(
                    taskId, operationId, active.Id, invocation, request.Actor, request.InitiatingPrincipal, allow.Authorization, intentRef),
                cancellationToken);
        }
        catch (Exception)
        {
            // Effect status is uncertain: Core Unknown Outcome, with no execution evidence and no exception details.
            var uncertain = ExecutionResult.Classified(FailureClass.UnknownOutcome);
            var faultAudit = await Close(CapabilityAuditOutcome.RuntimeFaultedEffectUncertain, uncertain, null, CancellationToken.None);
            var faultCompletion = await _completion.CompleteAsync(request, operation, task, active, uncertain, null, CancellationToken.None);
            return Applied(uncertain, null, faultCompletion, faultAudit, ExecutionBasis.RuntimeFaultEffectUncertain);
        }

        if (executed is not CapabilityExecutionResult.Outcome outcome)
        {
            return new ProtectedExecutionResult.RuntimeUnavailableBeforeExecution
            {
                Audit = await Close(CapabilityAuditOutcome.RuntimeUnavailableBeforeExecution, null, null, cancellationToken),
            };
        }

        // Audit closes first, but whatever happens there the authoritative outcome is applied to the Operation next.
        var audit = await Close(CapabilityAuditOutcome.Executed, outcome.Result, outcome.ExecutionEvidence, CancellationToken.None);
        var applied = await _completion.CompleteAsync(request, operation, task, active, outcome.Result, outcome.ExecutionEvidence, CancellationToken.None);
        return Applied(outcome.Result, outcome.ExecutionEvidence, applied, audit, ExecutionBasis.RuntimeOutcome);
    }

    private static ProtectedExecutionResult Applied(
        ExecutionResult execution, EvidenceReference? evidence, OperationWorkflowResult completion, CapabilityAuditStatus audit, ExecutionBasis basis) =>
        completion is OperationWorkflowResult.Completed or OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation or OperationWorkflowResult.CompletedWithUnreconciledOutcome
            ? new ProtectedExecutionResult.Executed(execution, evidence, completion) { Audit = audit, Basis = basis }
            : new ProtectedExecutionResult.ExecutedCompletionPending(execution, evidence, completion) { Audit = audit, Basis = basis };

    // Completion evidence, or else an Audit Gap Incident. Every durable intent goes through here exactly once.
    private async Task<CapabilityAuditStatus> RecordClosure(
        EvidenceReference intent,
        TaskId taskId,
        OperationId operationId,
        OperationAttemptId attemptId,
        CapabilityInvocationReference invocation,
        CapabilityAuditOutcome outcome,
        ExecutionResult? result,
        EvidenceReference? executionEvidence,
        CancellationToken cancellationToken)
    {
        var completed = await _audit.RecordCompletionAsync(
            new CapabilityAuditCompletion(intent, taskId, operationId, attemptId, invocation, outcome, result, executionEvidence, _clock.Now()),
            cancellationToken);
        if (completed is AuditRecordResult.Recorded)
        {
            return CapabilityAuditStatus.Closed;
        }

        var gap = await _audit.RecordGapIncidentAsync(
            new CapabilityAuditGapIncident(intent, taskId, operationId, attemptId, invocation, _clock.Now()), cancellationToken);
        return gap is AuditRecordResult.Recorded ? CapabilityAuditStatus.GapRecorded : CapabilityAuditStatus.GapUnrecorded;
    }
}
