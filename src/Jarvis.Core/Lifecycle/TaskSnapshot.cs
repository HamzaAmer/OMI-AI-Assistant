using System.Collections.Immutable;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Lifecycle;

/// <summary>
/// An immutable value describing a Task as Core sees it: state, Wait Reason, Primary Task Executor,
/// active Task Execution Attempt and the identities of ended attempts.
/// Core never mutates a snapshot; a decision yields a new one. The snapshot carries no repository
/// revision or version metadata.
/// The constructor does not validate: a snapshot loaded from outside may already be inconsistent,
/// and <see cref="TaskLifecycle.Decide"/> reports that as a structured rejection.
/// </summary>
public sealed record TaskSnapshot
{
    public TaskSnapshot(
        TaskId id,
        TaskState state,
        WaitReason? waitReason,
        ExecutorReference? executor,
        ExecutionAttemptId? activeAttempt,
        IEnumerable<EndedExecutionAttempt>? endedAttempts)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(state);
        Id = id;
        State = state;
        WaitReason = waitReason;
        Executor = executor;
        ActiveAttempt = activeAttempt;
        EndedAttempts = endedAttempts is null ? ImmutableArray<EndedExecutionAttempt>.Empty : [.. endedAttempts];
    }

    public TaskId Id { get; }

    public TaskState State { get; }

    /// <summary>Present exactly while WAITING.</summary>
    public WaitReason? WaitReason { get; }

    /// <summary>Present exactly while RUNNING.</summary>
    public ExecutorReference? Executor { get; }

    /// <summary>Present exactly while RUNNING.</summary>
    public ExecutionAttemptId? ActiveAttempt { get; }

    /// <summary>Attempts that have ended, oldest first, each with its Attempt Termination reason.</summary>
    public ImmutableArray<EndedExecutionAttempt> EndedAttempts { get; }

    /// <summary>A new Task in CREATED with no executor, attempt or wait reason.</summary>
    public static TaskSnapshot NewTask(TaskId id) => new(id, TaskState.Created, null, null, null, null);

    /// <summary>Returns every Core invariant this snapshot violates (empty when consistent).</summary>
    public IReadOnlyList<Violation> Validate()
    {
        var violations = new List<Violation>();
        CollectViolations(violations);
        return violations;
    }

    internal void CollectViolations(List<Violation> violations)
    {
        if (!TaskState.IsCanonical(State))
        {
            violations.Add(Inconsistent("state.undefined"));
            return;
        }

        if (ReferenceEquals(State, TaskState.Running))
        {
            if (Executor is null)
            {
                violations.Add(Inconsistent("running.executor.missing"));
            }

            if (ActiveAttempt is null)
            {
                violations.Add(Inconsistent("running.attempt.missing"));
            }
        }
        else
        {
            if (Executor is not null)
            {
                violations.Add(Inconsistent("executor.outsideRunning"));
            }

            if (ActiveAttempt is not null)
            {
                violations.Add(Inconsistent("attempt.outsideRunning"));
            }
        }

        if (ReferenceEquals(State, TaskState.Waiting))
        {
            if (WaitReason is null)
            {
                violations.Add(Inconsistent("waiting.reason.missing"));
            }
            else if (!Lifecycle.WaitReason.IsValid(WaitReason))
            {
                violations.Add(Inconsistent("waiting.reason.undefined"));
            }
        }
        else if (WaitReason is not null)
        {
            violations.Add(Inconsistent("waitReason.outsideWaiting"));
        }

        if (EndedAttempts.IsDefault || EndedAttempts.Any(ended => ended is null || ended.Id is null))
        {
            violations.Add(Inconsistent("attempts.ended.malformed"));
        }
        else
        {
            if (EndedAttempts.Select(ended => ended.Id).Distinct().Count() != EndedAttempts.Length)
            {
                violations.Add(Inconsistent("attempts.ended.duplicate"));
            }
            else if (ActiveAttempt is not null && EndedAttempts.Any(ended => ended.Id.Equals(ActiveAttempt)))
            {
                violations.Add(Inconsistent("attempt.active.alreadyEnded"));
            }

            if (EndedAttempts.Any(ended => !AttemptTerminationReason.IsCanonical(ended.Termination)))
            {
                violations.Add(Inconsistent("attempts.ended.termination.undefined"));
            }
        }
    }

    private static Violation Inconsistent(string rule) => new(ViolationCategory.InconsistentInputState, rule);

    public bool Equals(TaskSnapshot? other) =>
        other is not null
        && Id.Equals(other.Id)
        && ReferenceEquals(State, other.State)
        && Equals(WaitReason, other.WaitReason)
        && Equals(Executor, other.Executor)
        && Equals(ActiveAttempt, other.ActiveAttempt)
        && EndedAttempts.SequenceEqual(other.EndedAttempts);

    public override int GetHashCode() => HashCode.Combine(Id, State, WaitReason, Executor, ActiveAttempt, EndedAttempts.Length);
}