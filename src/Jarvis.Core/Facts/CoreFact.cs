using Jarvis.Core.Identity;

namespace Jarvis.Core.Facts;

/// <summary>
/// A Core-owned semantic fact: an already-decided state change, produced by an accepted Core decision as a
/// deterministic output. Core never publishes a fact: the application layer receives it with the decision and wraps it in
/// a contract envelope. A fact is neither an audit record nor Memory, carries no identity of its own (the application
/// layer supplies the envelope's message identity) and has no serialization or transport. Only Core can create one.
/// </summary>
public abstract record CoreFact
{
    private protected CoreFact(TaskId taskId, Timestamp occurredAt)
    {
        TaskId = taskId;
        OccurredAt = occurredAt;
    }

    public TaskId TaskId { get; }

    /// <summary>The explicit time supplied for the change this fact describes.</summary>
    public Timestamp OccurredAt { get; }
}