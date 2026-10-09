using System.Collections.Immutable;
using Jarvis.Core.Failure;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Operations;

/// <summary>The outcome of associating a Task Execution Result with an ended Task Execution Attempt. Only Core constructs one.</summary>
public abstract record TaskExecutionResultDecision
{
    private protected TaskExecutionResultDecision()
    {
    }

    public abstract bool IsAccepted { get; }
}

/// <summary>The result is associated with its ended attempt; <see cref="Recorded"/> is the new set of known results.</summary>
public sealed record TaskExecutionResultAccepted : TaskExecutionResultDecision
{
    internal TaskExecutionResultAccepted(ImmutableArray<TaskExecutionResult> recorded, TaskExecutionResult added)
    {
        Recorded = recorded;
        Added = added;
    }

    public ImmutableArray<TaskExecutionResult> Recorded { get; }

    public TaskExecutionResult Added { get; }

    public override bool IsAccepted => true;

    public bool Equals(TaskExecutionResultAccepted? other) =>
        other is not null && Added.Equals(other.Added) && Recorded.SequenceEqual(other.Recorded);

    public override int GetHashCode() => HashCode.Combine(Added, Recorded.Length);
}

/// <summary>The result was refused; nothing was recorded and the Task is unchanged.</summary>
public sealed record TaskExecutionResultRejected : TaskExecutionResultDecision
{
    internal TaskExecutionResultRejected(IEnumerable<OperationViolation> violations) => Violations = [.. violations];

    public ImmutableArray<OperationViolation> Violations { get; }

    public OperationViolationCategory PrimaryCategory => Violations[0].Category;

    public override bool IsAccepted => false;

    public bool Equals(TaskExecutionResultRejected? other) => other is not null && Violations.SequenceEqual(other.Violations);

    public override int GetHashCode() => HashCode.Combine(Violations.Length, Violations.IsDefaultOrEmpty ? 0 : Violations[0].GetHashCode());
}

/// <summary>
/// Associates a Task Execution Result with the ended Task Execution Attempt it describes. An ended attempt has at most one
/// result and need not have any: the known outcome may be genuinely unavailable, so nothing here requires completeness.
/// Pure and deterministic; it reads the Task as an immutable snapshot, never changes it, and does not move it between states.
/// </summary>
public static class TaskExecutionResultAssociation
{
    public static TaskExecutionResultDecision Associate(TaskSnapshot task, IEnumerable<TaskExecutionResult> recorded, TaskExecutionResult candidate)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(candidate);

        if (task.Validate().Count > 0)
        {
            return new TaskExecutionResultRejected([new OperationViolation(OperationViolationCategory.TaskPreconditionNotMet, "task.inconsistent")]);
        }

        var known = recorded.ToList();
        var endedIds = task.EndedAttempts.Select(ended => ended.Id).ToList();
        var violations = new List<OperationViolation>();

        void Refuse(string rule) => violations.Add(new OperationViolation(OperationViolationCategory.ResultAssociation, rule));

        // The results already known must themselves be sound: of this Task, for ended attempts, at most one per attempt.
        if (known.Any(result => result is null))
        {
            Refuse("result.recorded.malformed");
        }
        else
        {
            if (known.Any(result => !result.TaskId.Equals(task.Id)))
            {
                Refuse("result.recorded.otherTask");
            }

            if (known.Select(result => result.ExecutionAttemptId).Distinct().Count() != known.Count)
            {
                Refuse("result.recorded.duplicateAttempt");
            }

            if (known.Any(result => !endedIds.Contains(result.ExecutionAttemptId)))
            {
                Refuse("result.recorded.notEndedAttempt");
            }
        }

        if (violations.Count > 0)
        {
            return new TaskExecutionResultRejected(violations);
        }

        if (!candidate.TaskId.Equals(task.Id))
        {
            Refuse("result.task.mismatch");
        }

        if (task.ActiveAttempt is not null && candidate.ExecutionAttemptId.Equals(task.ActiveAttempt))
        {
            Refuse("result.attempt.notEnded");
        }
        else if (!endedIds.Contains(candidate.ExecutionAttemptId))
        {
            Refuse("result.attempt.unknownToTask");
        }

        if (known.Any(result => result.ExecutionAttemptId.Equals(candidate.ExecutionAttemptId)))
        {
            Refuse("result.attempt.duplicate");
        }

        return violations.Count > 0
            ? new TaskExecutionResultRejected(violations)
            : new TaskExecutionResultAccepted(ImmutableArray.CreateRange(known.Append(candidate)), candidate);
    }
}