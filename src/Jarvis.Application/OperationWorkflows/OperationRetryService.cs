using System.Collections.Immutable;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Facts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Application.OperationWorkflows;

/// <summary>
/// Starts a retry attempt of an Operation (same OperationId, new OperationAttemptId, under the Task's active execution attempt).
/// Retry evidence is kept apart by failure kind: only the safety port can supply safe-retry evidence (transient failure) and only
/// the retry policy port can supply policy eligibility (policy failure). A success, a permanent failure, a terminal reconciliation
/// or an unreconciled Unknown Outcome is never retried. It does not reconcile, and starts no first attempt. Conflicts are reported,
/// not retried; facts are published only after the Operation is stored.
/// </summary>
public sealed class OperationRetryService(
    ITaskRepository tasks,
    IOperationRepository operations,
    IOperationRetrySafetyPort safety,
    IOperationRetryPolicyPort policy,
    IClock clock,
    IIdentityGenerator identities,
    EventPublicationCoordinator events,
    EnvironmentReference environment)
{
    public async Task<OperationWorkflowResult> StartRetryAttemptAsync(StartRetryAttemptRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await operations.LoadAsync(request.OperationId, cancellationToken) is not OperationLoaded operation)
        {
            return new OperationWorkflowResult.OperationNotFound(request.OperationId);
        }

        var taskId = operation.Operation.TaskId;
        if (await tasks.LoadAsync(taskId, cancellationToken) is not TaskLoaded task)
        {
            return new OperationWorkflowResult.TaskNotFound(taskId);
        }

        if (!ReferenceEquals(task.Snapshot.State, TaskState.Running) || task.Snapshot.ActiveAttempt is null)
        {
            return new OperationWorkflowResult.TaskNotRunning(task.Snapshot.State);
        }

        var inconsistent = OperationTaskConsistency.Validate(operation.Operation, task.Snapshot);
        if (inconsistent.Count > 0)
        {
            return new OperationWorkflowResult.CoreRejected([.. inconsistent]);
        }

        var op = operation.Operation;
        if (op.HasActiveAttempt)
        {
            return new OperationWorkflowResult.ActiveAttemptExists();
        }

        // What the previous attempt ended with decides whether a retry is possible and what evidence it needs.
        if (op.HasUnresolvedUnknownOutcome)
        {
            return new OperationWorkflowResult.OutcomeReconciliationRequired();
        }

        if (op.LastCompletedAttempt is not { } previous || op.IsSucceeded || op.IsTerminallyFailed)
        {
            return new OperationWorkflowResult.RetryNotAllowed();
        }

        EvidenceReference? safeRetry = null;
        EvidenceReference? policyEligibility = null;
        var classification = previous.Result.Classification;
        if (ReferenceEquals(classification, FailureClass.TransientFailure))
        {
            var assessed = await safety.AssessAsync(taskId, op.Id, previous.Id, cancellationToken);
            if (assessed is not RetrySafetyResult.Safe safe)
            {
                return assessed is RetrySafetyResult.Unsafe
                    ? new OperationWorkflowResult.RetryUnsafe()
                    : new OperationWorkflowResult.RetrySafetyUnavailable();
            }

            safeRetry = safe.Evidence;
        }
        else if (ReferenceEquals(classification, FailureClass.PolicyFailure))
        {
            var evaluated = await policy.EvaluateAsync(taskId, op.Id, previous.Id, cancellationToken);
            if (evaluated is not RetryPolicyResult.Eligible eligible)
            {
                return evaluated is RetryPolicyResult.Denied
                    ? new OperationWorkflowResult.RetryPolicyDenied()
                    : new OperationWorkflowResult.RetryPolicyUnavailable();
            }

            policyEligibility = eligible.Evidence;
        }
        else if (!op.IsSafeToRetryAfterReconciliation)
        {
            // Permanent failure, or any other result Core does not make retryable. (A reconciled "safe to execute again" outcome
            // needs no further evidence.)
            return new OperationWorkflowResult.RetryNotAllowed();
        }

        var decided = OperationExecution.StartAttempt(
            op,
            task.Snapshot,
            new StartAttemptContext
            {
                NewAttemptId = identities.NewOperationAttemptId(),
                ExecutionAttemptId = task.Snapshot.ActiveAttempt,
                StartedAt = clock.Now(),
                SafeRetryEvidence = safeRetry,
                PolicyRetryEligibilityEvidence = policyEligibility,
            });
        if (decided is not OperationAccepted accepted)
        {
            return new OperationWorkflowResult.CoreRejected(((OperationRejected)decided).Violations);
        }

        var saved = await operations.SaveAsync(accepted.Result, operation.Revision, task.Revision, cancellationToken);
        if (saved is not OperationSaved ok)
        {
            return saved is TaskRevisionConflict
                ? new OperationWorkflowResult.TaskRevisionConflict()
                : new OperationWorkflowResult.OperationConflict();
        }

        return new OperationWorkflowResult.Started(accepted.Result, ok.NewRevision, accepted.Facts)
        {
            Publication = await Publish(request, accepted.Facts, cancellationToken),
        };
    }

    private Task<EventPublicationResult> Publish(StartRetryAttemptRequest request, ImmutableArray<CoreFact> facts, CancellationToken cancellationToken) =>
        events.PublishFactsAsync(
            facts,
            new FactPublicationContext(request.Actor, request.InitiatingPrincipal, request.Correlation ?? identities.NewCorrelationId(), request.Causation, environment),
            cancellationToken);
}
