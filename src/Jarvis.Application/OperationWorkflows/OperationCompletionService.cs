using System.Collections.Immutable;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Application.OperationWorkflows;

/// <summary>
/// Completes the active Operation Attempt with an authoritative result. A known outcome stores only the Operation, guarded by the
/// Operation and Task revisions read. An Unknown Outcome carries a mandatory Core requirement (the Task moves RUNNING to WAITING
/// for Outcome Reconciliation), so the updated Operation and Task are committed together through one atomic port or not at all.
/// Conflicts are reported, never retried; facts are published only after the commit (Operation facts, then Task facts); a
/// publication failure never rolls anything back. No Policy, Audit, retry, reconciliation or capability execution is involved.
/// </summary>
public sealed class OperationCompletionService(
    ITaskRepository tasks,
    IOperationRepository operations,
    IOperationAttemptResultPort results,
    IOperationTaskCommitPort commit,
    IClock clock,
    IIdentityGenerator identities,
    EventPublicationCoordinator events,
    EnvironmentReference environment)
{
    public async Task<OperationWorkflowResult> CompleteActiveAttemptAsync(
        CompleteActiveOperationAttemptRequest request, CancellationToken cancellationToken = default)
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

        if (operation.Operation.ActiveAttempt is not { } active)
        {
            return new OperationWorkflowResult.NoActiveAttempt();
        }

        var reported = await results.GetResultAsync(taskId, operation.Operation.Id, active.Id, cancellationToken);
        if (reported is not OperationAttemptResult.Available available)
        {
            return reported is OperationAttemptResult.NotReady
                ? new OperationWorkflowResult.ResultNotReady()
                : new OperationWorkflowResult.ResultUnavailable();
        }

        var now = clock.Now();
        var decided = OperationExecution.CompleteAttempt(
            operation.Operation, new CompleteAttemptContext { AttemptId = active.Id, Result = available.Result, CompletedAt = now });
        if (decided is not OperationAccepted accepted)
        {
            return new OperationWorkflowResult.CoreRejected(((OperationRejected)decided).Violations);
        }

        // Core states what the completion obliges of the Task: only for an Unknown Outcome, and only while the Task is RUNNING.
        var outstanding = accepted.RequiresOutcomeReconciliation
            ? OperationTaskConsistency.OutstandingRequirement(accepted.Result, task.Snapshot)
            : null;
        if (outstanding is null)
        {
            return await CompleteOperationOnly(request, accepted, operation, task, cancellationToken);
        }

        var transition = TaskLifecycle.Decide(
            task.Snapshot,
            outstanding.To,
            new TransitionContext
            {
                Timestamp = now,
                WaitReason = outstanding.WaitReason,
                AttemptTermination = AttemptTerminationReason.Waiting,
                Cause = available.Evidence,
            });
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

        // The Operation outcome causes the Task transition, so its facts come first; each decision keeps its own fact order.
        ImmutableArray<CoreFact> facts = [.. accepted.Facts, .. taskAccepted.Facts];
        return new OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation(
            accepted.Result, done.NewOperationRevision, taskAccepted.Result, done.NewTaskRevision, facts)
        {
            Publication = await Publish(request, facts, cancellationToken),
        };
    }

    private async Task<OperationWorkflowResult> CompleteOperationOnly(
        CompleteActiveOperationAttemptRequest request,
        OperationAccepted accepted,
        OperationLoaded operation,
        TaskLoaded task,
        CancellationToken cancellationToken)
    {
        var saved = await operations.SaveAsync(accepted.Result, operation.Revision, task.Revision, cancellationToken);
        if (saved is not OperationSaved ok)
        {
            return saved is TaskRevisionConflict
                ? new OperationWorkflowResult.TaskRevisionConflict()
                : new OperationWorkflowResult.OperationConflict();
        }

        var publication = await Publish(request, accepted.Facts, cancellationToken);
        return accepted.RequiresOutcomeReconciliation
            ? new OperationWorkflowResult.CompletedWithUnreconciledOutcome(accepted.Result, ok.NewRevision, accepted.Facts) { Publication = publication }
            : new OperationWorkflowResult.Completed(accepted.Result, ok.NewRevision, accepted.Facts) { Publication = publication };
    }

    private Task<EventPublicationResult> Publish(CompleteActiveOperationAttemptRequest request, ImmutableArray<CoreFact> facts, CancellationToken cancellationToken) =>
        events.PublishFactsAsync(
            facts,
            new FactPublicationContext(request.Actor, request.InitiatingPrincipal, request.Correlation ?? identities.NewCorrelationId(), request.Causation, environment),
            cancellationToken);
}
