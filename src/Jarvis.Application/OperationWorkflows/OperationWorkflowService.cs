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
/// Operation registration and the start of an Operation's first attempt. Both decide from a Task snapshot, so both store the
/// result guarded by the Task revision they loaded: a stale Task can never commit an Operation change. The Task itself is never
/// changed, no Policy or Audit is used, and no capability is executed. Conflicts are reported, never retried, and the Core facts
/// are published only after the Operation is stored; a publication failure never rolls it back.
/// </summary>
public sealed class OperationWorkflowService(
    ITaskRepository tasks,
    IOperationRepository operations,
    IClock clock,
    IIdentityGenerator identities,
    EventPublicationCoordinator events,
    EnvironmentReference environment)
{
    public async Task<OperationWorkflowResult> RegisterAsync(RegisterOperationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await tasks.LoadAsync(request.TaskId, cancellationToken) is not TaskLoaded task)
        {
            return new OperationWorkflowResult.TaskNotFound(request.TaskId);
        }

        if (!ReferenceEquals(task.Snapshot.State, TaskState.Running))
        {
            return new OperationWorkflowResult.TaskNotRunning(task.Snapshot.State);
        }

        var decided = OperationExecution.Register(
            task.Snapshot, new RegisterOperationContext { OperationId = identities.NewOperationId(), RegisteredAt = clock.Now() });
        if (decided is not OperationAccepted accepted)
        {
            return new OperationWorkflowResult.CoreRejected(((OperationRejected)decided).Violations);
        }

        var saved = await operations.CreateAsync(accepted.Result, task.Revision, cancellationToken);
        if (Failure(saved) is { } failure)
        {
            return failure;
        }

        return new OperationWorkflowResult.Registered(accepted.Result, ((OperationSaved)saved).NewRevision, accepted.Facts)
        {
            Publication = await Publish(request, accepted.Facts, cancellationToken),
        };
    }

    public async Task<OperationWorkflowResult> StartFirstAttemptAsync(StartFirstOperationAttemptRequest request, CancellationToken cancellationToken = default)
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

        // Only the first attempt: any earlier or active attempt means this would be a retry, which needs evidence not handled here.
        if (operation.Operation.HasActiveAttempt || !operation.Operation.CompletedAttempts.IsDefaultOrEmpty)
        {
            return new OperationWorkflowResult.NotFirstAttempt();
        }

        var decided = OperationExecution.StartAttempt(
            operation.Operation,
            task.Snapshot,
            new StartAttemptContext
            {
                NewAttemptId = identities.NewOperationAttemptId(),
                ExecutionAttemptId = task.Snapshot.ActiveAttempt,
                StartedAt = clock.Now(),
            });
        if (decided is not OperationAccepted accepted)
        {
            return new OperationWorkflowResult.CoreRejected(((OperationRejected)decided).Violations);
        }

        var saved = await operations.SaveAsync(accepted.Result, operation.Revision, task.Revision, cancellationToken);
        if (Failure(saved) is { } failure)
        {
            return failure;
        }

        return new OperationWorkflowResult.Started(accepted.Result, ((OperationSaved)saved).NewRevision, accepted.Facts)
        {
            Publication = await Publish(request, accepted.Facts, cancellationToken),
        };
    }

    private static OperationWorkflowResult? Failure(OperationSaveResult saved) => saved switch
    {
        OperationSaved => null,
        TaskRevisionConflict => new OperationWorkflowResult.TaskRevisionConflict(),
        _ => new OperationWorkflowResult.OperationConflict(),
    };

    private Task<EventPublicationResult> Publish(OperationWorkflowRequest request, ImmutableArray<CoreFact> facts, CancellationToken cancellationToken) =>
        events.PublishFactsAsync(
            facts,
            new FactPublicationContext(request.Actor, request.InitiatingPrincipal, request.Correlation ?? identities.NewCorrelationId(), request.Causation, environment),
            cancellationToken);
}
