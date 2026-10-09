using System.Collections.Immutable;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Lifecycle;

// The Task-side Core facts named by the frozen design. Each describes a state change Core has already decided.

/// <summary>A Task was created.</summary>
public sealed record TaskCreated : CoreFact
{
    internal TaskCreated(TaskId taskId, Timestamp occurredAt) : base(taskId, occurredAt)
    {
    }
}

/// <summary>A Task changed state: from, to, the Wait Reason where applicable, and the cause where one was supplied.</summary>
public sealed record TaskStateChanged : CoreFact
{
    internal TaskStateChanged(TaskId taskId, Timestamp occurredAt, TaskState from, TaskState to, WaitReason? waitReason, EvidenceReference? cause)
        : base(taskId, occurredAt)
    {
        From = from;
        To = to;
        WaitReason = waitReason;
        Cause = cause;
    }

    public TaskState From { get; }

    public TaskState To { get; }

    public WaitReason? WaitReason { get; }

    public EvidenceReference? Cause { get; }
}

/// <summary>A Task Execution Attempt started under a Primary Task Executor.</summary>
public sealed record ExecutionAttemptStarted : CoreFact
{
    internal ExecutionAttemptStarted(TaskId taskId, Timestamp occurredAt, ExecutionAttemptId attemptId, ExecutorReference executor)
        : base(taskId, occurredAt)
    {
        AttemptId = attemptId;
        Executor = executor;
    }

    public ExecutionAttemptId AttemptId { get; }

    public ExecutorReference Executor { get; }
}

/// <summary>A Task Execution Attempt ended, with its Attempt Termination reason.</summary>
public sealed record ExecutionAttemptEnded : CoreFact
{
    internal ExecutionAttemptEnded(TaskId taskId, Timestamp occurredAt, ExecutionAttemptId attemptId, AttemptTerminationReason termination)
        : base(taskId, occurredAt)
    {
        AttemptId = attemptId;
        Termination = termination;
    }

    public ExecutionAttemptId AttemptId { get; }

    public AttemptTerminationReason Termination { get; }
}

/// <summary>An executor handoff was recorded when an attempt ended.</summary>
public sealed record ExecutorHandoffRecorded : CoreFact
{
    internal ExecutorHandoffRecorded(TaskId taskId, Timestamp occurredAt, ExecutionAttemptId endedAttemptId, EvidenceReference handoffRecord)
        : base(taskId, occurredAt)
    {
        EndedAttemptId = endedAttemptId;
        HandoffRecord = handoffRecord;
    }

    public ExecutionAttemptId EndedAttemptId { get; }

    public EvidenceReference HandoffRecord { get; }
}

/// <summary>A control action (pause, resume or cancel) was accepted.</summary>
public sealed record ControlActionAccepted : CoreFact
{
    internal ControlActionAccepted(TaskId taskId, Timestamp occurredAt, ControlCommand command) : base(taskId, occurredAt) => Command = command;

    public ControlCommand Command { get; }
}

/// <summary>A newly created Task and the fact that it was created.</summary>
public sealed record CreatedTask
{
    internal CreatedTask(TaskSnapshot task, TaskCreated fact)
    {
        Task = task;
        Fact = fact;
    }

    public TaskSnapshot Task { get; }

    public TaskCreated Fact { get; }

    public ImmutableArray<CoreFact> Facts => [Fact];
}