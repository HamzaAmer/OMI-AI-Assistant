using System.Collections.Immutable;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Application.OperationWorkflows;

/// <summary>
/// Reconciles an Operation's Unknown Outcome with the disposition and evidence the reconciliation port reports. If the Task is
/// waiting for exactly this (WAITING, Outcome Reconciliation), Core's own disposition-to-state mapping moves it on, and the updated
/// Operation and Task are committed atomically. Otherwise only the Operation is stored; the Task is never overridden. It never
/// starts a retry. Conflicts are reported, not retried; facts (Operation first, then Task) are published after the commit.
/// </summary>
public sealed class OperationReconciliationService(
    ITaskRepository tasks,
    IOperationRepository operations,
    IOperationOutcomeReconciliationPort reconciliation,
    IOperationTaskCommitPort commit,
    IClock clock,
    IIdentityGenerator identities,
    EventPublicationCoordinator events,
    EnvironmentReference environment)
{
    public async Task<OperationWorkflowResult> ReconcileOutcomeAsync(ReconcileOutcomeRequest request, CancellationToken cancellationToken = default)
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

        var inconsistent = OperationTaskConsistency.Validate(operation.Operation, task.Snapshot);
        if (inconsistent.Count > 0)
        {
            return new OperationWorkflowResult.CoreRejected([.. inconsistent]);
        }

        if (!operation.Operation.HasUnresolvedUnknownOutcome || operation.Operation.LastCompletedAttempt is not { } unknown)
        {
            return new OperationWorkflowResult.NotAwaitingReconciliation();
        }

        var reported = await reconciliation.ReconcileAsync(taskId, operation.Operation.Id, unknown.Id, cancellationToken);
        if (reported is not OutcomeReconciliationResult.Resolved resolved || !resolved.Disposition.IsResolving)
        {
            return reported is OutcomeReconciliationResult.Unavailable
                ? new OperationWorkflowResult.ReconciliationUnavailable()
                : new OperationWorkflowResult.ReconciliationUnresolved();
        }

        var now = clock.Now();
        var evidence = new ReconciliationDispositionEvidence(resolved.Disposition, resolved.Evidence);
        var decided = OperationExecution.RecordReconciliation(
            operation.Operation, new ReconcileContext { Disposition = evidence, ReconciledAt = now });
        if (decided is not OperationAccepted accepted)
        {
            return new OperationWorkflowResult.CoreRejected(((OperationRejected)decided).Violations);
        }

        // Core's lifecycle ties each resolving disposition to exactly one way out of an Outcome Reconciliation wait.
        var waitingForThis = ReferenceEquals(task.Snapshot.State, TaskState.Waiting) && task.Snapshot.WaitReason is { IsOutcomeReconciliation: true };
        if (!waitingForThis)
        {
            return await ReconcileOperationOnly(request, accepted, operation, task, cancellationToken);
        }

        var target = TargetFor(resolved.Disposition);
        var transition = TaskLifecycle.Decide(
            task.Snapshot,
            target,
            new TransitionContext { Timestamp = now, ReconciliationDisposition = evidence, Cause = resolved.Evidence });
        if (transition is not TransitionAccepted taskAccepted)
        {
            return new OperationWorkflowResult.ConsistencyRequirementRejected(((TransitionRejected)transition).Violations);
        }

        var committed = await commit.CommitAsync(accepted.Result, taskAccepted.Result, operation.Revision, task.Revision, cancellationToken);
        if (committed is not OperationTaskCommitResult.Committed done)
        {
            return committed is OperationTaskCommitResult.TaskConflict
                ? new OperationWorkflowResult.TaskRevisionConflict()
                : new OperationWorkflowResult.OperationConflict();
        }

        ImmutableArray<CoreFact> facts = [.. accepted.Facts, .. taskAccepted.Facts];
        return new OperationWorkflowResult.ReconciledWithTaskTransition(
            accepted.Result, done.NewOperationRevision, taskAccepted.Result, done.NewTaskRevision, facts)
        {
            Publication = await Publish(request, facts, cancellationToken),
        };
    }

    // The frozen mapping that Core enforces on WAITING (Outcome Reconciliation) to READY / SUCCEEDED / FAILED.
    private static TaskState TargetFor(ReconciliationDisposition disposition) =>
        ReferenceEquals(disposition, ReconciliationDisposition.SafeFurtherExecution) ? TaskState.Ready
        : ReferenceEquals(disposition, ReconciliationDisposition.ConfirmedPreviousSuccess) ? TaskState.Succeeded
        : TaskState.Failed;

    private async Task<OperationWorkflowResult> ReconcileOperationOnly(
        ReconcileOutcomeRequest request, OperationAccepted accepted, OperationLoaded operation, TaskLoaded task, CancellationToken cancellationToken)
    {
        var saved = await operations.SaveAsync(accepted.Result, operation.Revision, task.Revision, cancellationToken);
        if (saved is not OperationSaved ok)
        {
            return saved is TaskRevisionConflict
                ? new OperationWorkflowResult.TaskRevisionConflict()
                : new OperationWorkflowResult.OperationConflict();
        }

        return new OperationWorkflowResult.Reconciled(accepted.Result, ok.NewRevision, accepted.Facts)
        {
            Publication = await Publish(request, accepted.Facts, cancellationToken),
        };
    }

    private Task<EventPublicationResult> Publish(ReconcileOutcomeRequest request, ImmutableArray<CoreFact> facts, CancellationToken cancellationToken) =>
        events.PublishFactsAsync(
            facts,
            new FactPublicationContext(request.Actor, request.InitiatingPrincipal, request.Correlation ?? identities.NewCorrelationId(), request.Causation, environment),
            cancellationToken);
}
