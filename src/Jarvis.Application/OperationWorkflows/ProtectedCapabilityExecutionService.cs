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
/// exception is never read as "nothing happened": the audit intent is closed and the exception propagates.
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
        Task<CapabilityAuditStatus> Close(CapabilityAuditOutcome outcome, ExecutionResult? result = null, EvidenceReference? evidence = null) =>
            RecordClosure(intentRef, taskId, operationId, active.Id, invocation, outcome, result, evidence, cancellationToken);

        // A Policy Engine that cannot answer (or throws) creates no authority; nothing has been dispatched yet.
        CapabilityPolicyDecision decision;
        try
        {
            decision = await _policy.DecideAsync(
                new CapabilityPolicyRequest(taskId, operationId, active.Id, invocation, request.Actor, request.InitiatingPrincipal, intentRef),
                cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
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
                var deniedAudit = await Close(CapabilityAuditOutcome.PolicyDenied, denied);
                var completion = await _completion.CompleteAsync(request, operation, task, active, denied, null, cancellationToken);
                return new ProtectedExecutionResult.PolicyDenied(completion) { Audit = deniedAudit };
            }

            return new ProtectedExecutionResult.PolicyUnavailable { Audit = await Close(CapabilityAuditOutcome.PolicyUnavailable) };
        }

        // The Runtime is the final enforcement point. Its answer is taken as it is.
        CapabilityExecutionResult executed;
        try
        {
            executed = await _runtime.ExecuteAsync(
                new CapabilityExecutionRequest(
                    taskId, operationId, active.Id, invocation, request.Actor, request.InitiatingPrincipal, allow.Authorization, intentRef),
                cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Not an answer: the effect may or may not have happened. Never read as "nothing happened" and never reclassified here.
            await Close(CapabilityAuditOutcome.RuntimeFaultedEffectUncertain);
            throw;
        }

        if (executed is not CapabilityExecutionResult.Outcome outcome)
        {
            return new ProtectedExecutionResult.RuntimeUnavailableBeforeExecution
            {
                Audit = await Close(CapabilityAuditOutcome.RuntimeUnavailableBeforeExecution),
            };
        }

        // Audit closes first, but whatever happens there the authoritative outcome is applied to the Operation next.
        var audit = await Close(CapabilityAuditOutcome.Executed, outcome.Result, outcome.ExecutionEvidence);
        var applied = await _completion.CompleteAsync(request, operation, task, active, outcome.Result, outcome.ExecutionEvidence, cancellationToken);
        return applied is OperationWorkflowResult.Completed or OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation or OperationWorkflowResult.CompletedWithUnreconciledOutcome
            ? new ProtectedExecutionResult.Executed(outcome.Result, outcome.ExecutionEvidence, applied) { Audit = audit }
            : new ProtectedExecutionResult.ExecutedCompletionPending(outcome.Result, outcome.ExecutionEvidence, applied) { Audit = audit };
    }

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
