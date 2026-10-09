using System.Collections.Immutable;
using Jarvis.Core.Facts;

namespace Jarvis.Core.Lifecycle;

/// <summary>
/// The deterministic outcome of asking Core to change a Task: either an accepted decision carrying a
/// new snapshot, or a structured rejection. Core performs no external effect; persistence and
/// publication happen outside. Only Core can construct a decision: the constructors are internal and
/// the members are get-only, so an application cannot fabricate or edit an "accepted" decision.
/// </summary>
public abstract record TransitionDecision
{
    private protected TransitionDecision()
    {
    }

    public abstract bool IsAccepted { get; }
}

/// <summary>
/// The transition is valid. <see cref="Result"/> is the new state of the Task and
/// <see cref="OccurredAt"/> is the transition time supplied in the context, preserved here for the
/// application layer; it is not stored in the Task snapshot.
/// </summary>
public sealed record TransitionAccepted : TransitionDecision
{
    internal TransitionAccepted(TaskState from, TaskState to, TaskSnapshot result, Timestamp occurredAt, IEnumerable<CoreFact> facts)
    {
        From = from;
        To = to;
        Result = result;
        OccurredAt = occurredAt;
        Facts = [.. facts];
    }

    public TaskState From { get; }

    public TaskState To { get; }

    public TaskSnapshot Result { get; }

    /// <summary>The transition time supplied by the application layer in the explicit context.</summary>
    public Timestamp OccurredAt { get; }

    /// <summary>The Core facts this change produced, in a fixed order. Core never publishes them.</summary>
    public ImmutableArray<CoreFact> Facts { get; }

    public override bool IsAccepted => true;

    public bool Equals(TransitionAccepted? other) =>
        other is not null
        && ReferenceEquals(From, other.From)
        && ReferenceEquals(To, other.To)
        && Result.Equals(other.Result)
        && OccurredAt.Equals(other.OccurredAt)
        && Facts.SequenceEqual(other.Facts);

    public override int GetHashCode() => HashCode.Combine(From, To, Result, OccurredAt, Facts.Length);
}

/// <summary>The transition was refused; the input snapshot is unchanged.</summary>
public sealed record TransitionRejected : TransitionDecision
{
    internal TransitionRejected(IEnumerable<Violation> violations)
    {
        ArgumentNullException.ThrowIfNull(violations);
        Violations = [.. violations];
    }

    public override bool IsAccepted => false;

    /// <summary>All violations found, in check order (never empty).</summary>
    public ImmutableArray<Violation> Violations { get; }

    /// <summary>The category of the first violation found.</summary>
    public ViolationCategory PrimaryCategory => Violations[0].Category;

    public bool Equals(TransitionRejected? other) => other is not null && Violations.SequenceEqual(other.Violations);

    public override int GetHashCode() => HashCode.Combine(Violations.Length, Violations.IsDefaultOrEmpty ? 0 : Violations[0].GetHashCode());
}