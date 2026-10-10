using System.Collections.Immutable;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.TaskWorkflows;

/// <summary>
/// Task creation, readiness (CREATED to READY) and execution start (READY to RUNNING). Each workflow gets its identities, time and
/// executor itself, asks Core for the decision, stores it (never retrying a conflict) and only then publishes the resulting Core
/// facts. A publication failure never rolls back the committed Task. None of these transitions calls Policy or Audit, grants any
/// Capability authority, or starts an Operation.
/// </summary>
public sealed class TaskLifecycleService(
    ITaskRepository repository,
    IClock clock,
    IIdentityGenerator identities,
    ITaskReadinessDecisionPort readiness,
    IOperationRequirementQueryPort requirements,
    ITaskExecutorAssignmentPort executors,
    EventPublicationCoordinator events,
    EnvironmentReference environment)
{
    public async Task<TaskLifecycleResult> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var created = TaskLifecycle.Create(identities.NewTaskId(), clock.Now());

        if (await repository.CreateAsync(created.Task, cancellationToken) is not TaskSaved saved)
        {
            return new TaskLifecycleResult.RepositoryConflict();
        }

        return new TaskLifecycleResult.Created(created.Task, saved.NewRevision, created.Facts)
        {
            Publication = await Publish(request, created.Facts, cancellationToken),
        };
    }

    public async Task<TaskLifecycleResult> MarkReadyAsync(MarkTaskReadyRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await repository.LoadAsync(request.TaskId, cancellationToken) is not TaskLoaded loaded)
        {
            return new TaskLifecycleResult.TaskNotFound(request.TaskId);
        }

        if (!ReferenceEquals(loaded.Snapshot.State, TaskState.Created))
        {
            return new TaskLifecycleResult.NotApplicable(loaded.Snapshot.State);
        }

        var decision = await readiness.DecideReadinessAsync(loaded.Snapshot, cancellationToken);
        if (decision is not ReadinessDecision.Ready ready)
        {
            return decision is ReadinessDecision.NotReady
                ? new TaskLifecycleResult.NotReady()
                : new TaskLifecycleResult.ReadinessUnavailable();
        }

        var context = new TransitionContext { Timestamp = clock.Now(), Cause = ready.Cause };
        return await Transition(request, loaded, TaskState.Ready, context, (t, r, f) => new TaskLifecycleResult.MarkedReady(t, r, f), cancellationToken);
    }

    public async Task<TaskLifecycleResult> StartExecutionAsync(StartTaskExecutionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await repository.LoadAsync(request.TaskId, cancellationToken) is not TaskLoaded loaded)
        {
            return new TaskLifecycleResult.TaskNotFound(request.TaskId);
        }

        if (!ReferenceEquals(loaded.Snapshot.State, TaskState.Ready))
        {
            return new TaskLifecycleResult.NotApplicable(loaded.Snapshot.State);
        }

        // A Task with an unresolved Unknown Outcome must not re-enter RUNNING. Blocked before any executor or attempt identity.
        var requirement = await requirements.QueryAsync(request.TaskId, cancellationToken);
        if (requirement is not OperationRequirementResult.Clear)
        {
            return requirement is OperationRequirementResult.OutcomeReconciliationPending
                ? new TaskLifecycleResult.OutcomeReconciliationPending()
                : new TaskLifecycleResult.ConsistencyQueryUnavailable();
        }

        var assignment = await executors.AssignPrimaryExecutorAsync(request.TaskId, cancellationToken);
        if (assignment is not ExecutorAssignmentResult.Assigned assigned)
        {
            return assignment is ExecutorAssignmentResult.Rejected
                ? new TaskLifecycleResult.ExecutorRejected()
                : new TaskLifecycleResult.ExecutorUnavailable();
        }

        var context = new TransitionContext
        {
            Timestamp = clock.Now(),
            Executor = assigned.Executor,
            NewExecutionAttemptId = identities.NewExecutionAttemptId(),
        };
        return await Transition(request, loaded, TaskState.Running, context, (t, r, f) => new TaskLifecycleResult.Started(t, r, f), cancellationToken);
    }

    private async Task<TaskLifecycleResult> Transition(
        TaskLifecycleRequest request,
        TaskLoaded loaded,
        TaskState target,
        TransitionContext context,
        Func<TaskSnapshot, StateRevisionToken, ImmutableArray<CoreFact>, TaskLifecycleResult> success,
        CancellationToken cancellationToken)
    {
        var decided = TaskLifecycle.Decide(loaded.Snapshot, target, context);
        if (decided is not TransitionAccepted accepted)
        {
            return new TaskLifecycleResult.CoreRejected(((TransitionRejected)decided).Violations);
        }

        if (await repository.SaveAsync(accepted.Result, loaded.Revision, cancellationToken) is not TaskSaved saved)
        {
            return new TaskLifecycleResult.RepositoryConflict();
        }

        var result = success(accepted.Result, saved.NewRevision, accepted.Facts);
        return result with { Publication = await Publish(request, accepted.Facts, cancellationToken) };
    }

    private Task<EventPublicationResult> Publish(TaskLifecycleRequest request, IEnumerable<CoreFact> facts, CancellationToken cancellationToken) =>
        events.PublishFactsAsync(
            facts,
            new FactPublicationContext(request.Actor, request.InitiatingPrincipal, request.Correlation ?? identities.NewCorrelationId(), request.Causation, environment),
            cancellationToken);
}
