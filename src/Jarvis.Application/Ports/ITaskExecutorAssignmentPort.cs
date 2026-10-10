using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>The result of asking for the Primary Task Executor of a Task.</summary>
public abstract record ExecutorAssignmentResult
{
    private protected ExecutorAssignmentResult()
    {
    }

    /// <summary>The trusted assignment. The application supplies it to Core as the Task's Primary Executor.</summary>
    public sealed record Assigned(ExecutorReference Executor) : ExecutorAssignmentResult;

    /// <summary>No assignment could be obtained.</summary>
    public sealed record Unavailable : ExecutorAssignmentResult;

    /// <summary>The assignment authority declined to assign an executor.</summary>
    public sealed record Rejected : ExecutorAssignmentResult;
}

/// <summary>
/// Provides the trusted Primary Executor assignment needed to start a Task Execution Attempt. Callers of the application cannot
/// supply an executor. It grants no Capability authority, and assumes no scheduler, registry or transport.
/// </summary>
public interface ITaskExecutorAssignmentPort
{
    Task<ExecutorAssignmentResult> AssignPrimaryExecutorAsync(TaskId taskId, CancellationToken cancellationToken = default);
}
