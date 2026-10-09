using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Operations;

/// <summary>
/// Cross-checks an Operation against the Task it belongs to. Pure and deterministic: it reads two immutable values,
/// changes neither, and decides nothing. The Operation module and the Task lifecycle stay independent; this is the one
/// place that states what they must agree on.
/// </summary>
public static class OperationTaskConsistency
{
    /// <summary>
    /// Returns the ways the Operation and the Task contradict each other (empty when consistent):
    /// the Operation belongs to another Task, or one of its attempts ran under a Task Execution Attempt the Task never had.
    /// An attempt may still be in flight after its Task Execution Attempt ended; that is consistent.
    /// </summary>
    public static IReadOnlyList<OperationViolation> Validate(Operation operation, TaskSnapshot task)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(task);

        var violations = new List<OperationViolation>();

        void Inconsistent(string rule) => violations.Add(new OperationViolation(OperationViolationCategory.InconsistentTaskOperation, rule));

        if (!operation.TaskId.Equals(task.Id))
        {
            Inconsistent("operation.task.mismatch");
            return violations;
        }

        var knownExecutionAttempts = task.EndedAttempts.Select(ended => ended.Id).ToList();
        if (task.ActiveAttempt is not null)
        {
            knownExecutionAttempts.Add(task.ActiveAttempt);
        }

        var referenced = operation.CompletedAttempts.Select(attempt => attempt.ExecutionAttemptId).ToList();
        if (operation.ActiveAttempt is not null)
        {
            referenced.Add(operation.ActiveAttempt.ExecutionAttemptId);
        }

        if (referenced.Any(executionAttempt => !knownExecutionAttempts.Contains(executionAttempt)))
        {
            Inconsistent("operation.attempt.executionAttempt.unknownToTask");
        }

        return violations;
    }

    /// <summary>
    /// The Task transition the application layer is still obliged to request for this Operation, or null when none is
    /// outstanding. It is outstanding exactly while the Operation has an unresolved Unknown Outcome and the Task is
    /// still RUNNING. This lets the application layer verify the mandatory consistency obligation; Core applies nothing.
    /// </summary>
    public static RequiredTaskTransition? OutstandingRequirement(Operation operation, TaskSnapshot task)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(task);

        return operation.HasUnresolvedUnknownOutcome
               && operation.TaskId.Equals(task.Id)
               && ReferenceEquals(task.State, TaskState.Running)
            ? new RequiredTaskTransition(TaskState.Running, TaskState.Waiting, WaitReason.OutcomeReconciliation)
            : null;
    }
}