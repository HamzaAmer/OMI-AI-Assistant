using Jarvis.Core.Identity;

namespace Jarvis.Core.Lifecycle;

/// <summary>An ended Task Execution Attempt and why it ended (Attempt Termination), as kept in the Task's history.</summary>
public sealed record EndedExecutionAttempt(ExecutionAttemptId Id, AttemptTerminationReason Termination);