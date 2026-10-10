using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Identity;
using Jarvis.Core.Operations;

namespace Jarvis.Application.OperationWorkflows;

/// <summary>
/// Completes the active Operation Attempt with an authoritative result obtained from the result port. Applying the result is
/// delegated to the shared completion coordinator, which owns Core's completion semantics (known outcome, Unknown Outcome with its
/// atomic Task transition, late completion, and publication after persistence). This is also the recovery path for a protected
/// execution whose domain completion could not be persisted. No Policy, Audit, retry, reconciliation or capability execution is involved.
/// </summary>
public sealed class OperationCompletionService
{
    private readonly ITaskRepository _tasks;
    private readonly IOperationRepository _operations;
    private readonly IOperationAttemptResultPort _results;
    private readonly OperationCompletionCoordinator _completion;

    public OperationCompletionService(
        ITaskRepository tasks,
        IOperationRepository operations,
        IOperationAttemptResultPort results,
        IOperationTaskCommitPort commit,
        IClock clock,
        IIdentityGenerator identities,
        EventPublicationCoordinator events,
        EnvironmentReference environment)
    {
        _tasks = tasks;
        _operations = operations;
        _results = results;
        _completion = new OperationCompletionCoordinator(operations, commit, clock, identities, events, environment);
    }

    public async Task<OperationWorkflowResult> CompleteActiveAttemptAsync(
        CompleteActiveOperationAttemptRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await _operations.LoadAsync(request.OperationId, cancellationToken) is not OperationLoaded operation)
        {
            return new OperationWorkflowResult.OperationNotFound(request.OperationId);
        }

        var taskId = operation.Operation.TaskId;
        if (await _tasks.LoadAsync(taskId, cancellationToken) is not TaskLoaded task)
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

        var reported = await _results.GetResultAsync(taskId, operation.Operation.Id, active.Id, cancellationToken);
        if (reported is not OperationAttemptResult.Available available)
        {
            return reported is OperationAttemptResult.NotReady
                ? new OperationWorkflowResult.ResultNotReady()
                : new OperationWorkflowResult.ResultUnavailable();
        }

        return await _completion.CompleteAsync(request, operation, task, active, available.Result, available.Evidence, cancellationToken);
    }
}
