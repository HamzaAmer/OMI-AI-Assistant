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
/// The one place where a trusted Execution Result is applied to the active Operation Attempt. Both result-port completion and
/// protected capability execution delegate here, so Core's completion semantics are applied identically: a known outcome stores only
/// the Operation, an Unknown Outcome on a RUNNING Task commits the Operation and the required Task WAITING / Outcome Reconciliation
/// transition atomically, a late completion follows Core's rules, and facts are published only after persistence. It trusts its
/// inputs: callers must have obtained the result and evidence from a trusted port. It never retries or reloads.
/// </summary>
internal sealed class OperationCompletionCoordinator(
    IOperationRepository operations,
    IOperationTaskCommitPort commit,
    IClock clock,
    IIdentityGenerator identities,
    EventPublicationCoordinator events,
    EnvironmentReference environment)
{
    public async Task<OperationWorkflowResult> CompleteAsync(
        OperationWorkflowRequest request,
        OperationLoaded operation,
        TaskLoaded task,
        ActiveOperationAttempt active,
        ExecutionResult result,
        EvidenceReference? evidence,
        CancellationToken cancellationToken)
    {
        var now = clock.Now();
        var decided = OperationExecution.CompleteAttempt(
            operation.Operation, new CompleteAttemptContext { AttemptId = active.Id, Result = result, CompletedAt = now });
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
                Cause = evidence,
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
        OperationWorkflowRequest request,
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

    private Task<EventPublicationResult> Publish(OperationWorkflowRequest request, ImmutableArray<CoreFact> facts, CancellationToken cancellationToken) =>
        events.PublishFactsAsync(
            facts,
            new FactPublicationContext(request.Actor, request.InitiatingPrincipal, request.Correlation ?? identities.NewCorrelationId(), request.Causation, environment),
            cancellationToken);
}
