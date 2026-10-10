using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Application.TaskWorkflows;

/// <summary>
/// Closes a RUNNING Task whose goal was exactly one Operation, once that Operation has a known terminal outcome, using only Core's own
/// rules: a succeeded Operation concludes the Task as SUCCEEDED (attempt termination "completed", goal-complete evidence), and an
/// Operation that failed permanently, with no recovery path left, concludes it as FAILED (attempt termination "attempt failure", the
/// failure evidence as cause). The evidence is the authoritative result of the Operation's last attempt, read from the trusted result
/// port and checked against what the Operation recorded. Core ends the Task Execution Attempt and releases the executor in the same
/// decision. Nothing is closed while an attempt is active, an Unknown Outcome is unresolved (that Task waits for Outcome
/// Reconciliation), or a transient or policy failure could still be retried. A conflict is reported and never retried, a publication
/// failure never reopens anything, and no side effect is ever repeated: this workflow performs none.
/// </summary>
public sealed class TaskClosureService(
    ITaskRepository tasks,
    IOperationRepository operations,
    IOperationAttemptResultPort results,
    IClock clock,
    IIdentityGenerator identities,
    EventPublicationCoordinator events,
    EnvironmentReference environment)
{
    public async Task<TaskLifecycleResult> CloseAsync(CloseTaskForOperationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await operations.LoadAsync(request.OperationId, cancellationToken) is not OperationLoaded operation)
        {
            return new TaskLifecycleResult.OperationNotFound(request.OperationId);
        }

        var taskId = operation.Operation.TaskId;
        if (await tasks.LoadAsync(taskId, cancellationToken) is not TaskLoaded task)
        {
            return new TaskLifecycleResult.TaskNotFound(taskId);
        }

        if (OperationTaskConsistency.Validate(operation.Operation, task.Snapshot).Count > 0)
        {
            return new TaskLifecycleResult.InconsistentTaskOperation();
        }

        // Only a RUNNING Task is closed this way. A WAITING Task (Unknown Outcome) or a terminal one is left alone.
        if (!ReferenceEquals(task.Snapshot.State, TaskState.Running))
        {
            return new TaskLifecycleResult.NotApplicable(task.Snapshot.State);
        }

        var op = operation.Operation;
        if (op.HasActiveAttempt)
        {
            return new TaskLifecycleResult.NotClosable(ClosureBlocker.AttemptStillActive);
        }

        if (op.LastCompletedAttempt is not { } last)
        {
            return new TaskLifecycleResult.NotClosable(ClosureBlocker.NoCompletedAttempt);
        }

        if (op.HasUnresolvedUnknownOutcome)
        {
            return new TaskLifecycleResult.NotClosable(ClosureBlocker.UnresolvedUnknownOutcome);
        }

        TaskState target;
        AttemptTerminationReason termination;
        if (op.IsSucceeded)
        {
            (target, termination) = (TaskState.Succeeded, AttemptTerminationReason.Completed);
        }
        else if (op.IsTerminallyFailed)
        {
            (target, termination) = (TaskState.Failed, AttemptTerminationReason.AttemptFailure);
        }
        else
        {
            return new TaskLifecycleResult.NotClosable(ClosureBlocker.RetryStillPossible);
        }

        // The goal-complete or failure evidence is the authoritative result of the last attempt, and it must agree with the Operation.
        var reported = await results.GetResultAsync(taskId, op.Id, last.Id, cancellationToken);
        if (reported is not OperationAttemptResult.Available available
            || !ReferenceEquals(available.Result.Classification, last.Result.Classification))
        {
            return new TaskLifecycleResult.ClosureEvidenceUnavailable();
        }

        var context = new TransitionContext
        {
            Timestamp = clock.Now(),
            AttemptTermination = termination,
            GoalCompleteEvidence = ReferenceEquals(target, TaskState.Succeeded) ? available.Evidence : null,
            Cause = available.Evidence,
        };
        var decided = TaskLifecycle.Decide(task.Snapshot, target, context);
        if (decided is not TransitionAccepted accepted)
        {
            return new TaskLifecycleResult.CoreRejected(((TransitionRejected)decided).Violations);
        }

        if (await tasks.SaveAsync(accepted.Result, task.Revision, cancellationToken) is not TaskSaved saved)
        {
            return new TaskLifecycleResult.RepositoryConflict();
        }

        var publication = await events.PublishFactsAsync(
            accepted.Facts,
            new FactPublicationContext(request.Actor, request.InitiatingPrincipal, request.Correlation ?? identities.NewCorrelationId(), request.Causation, environment),
            cancellationToken);
        return new TaskLifecycleResult.Closed(accepted.Result, saved.NewRevision, accepted.Facts) { Publication = publication };
    }
}
