namespace Jarvis.Core.Lifecycle;

/// <summary>A (source, target) pair of Task states.</summary>
public readonly record struct TaskTransition(TaskState From, TaskState To);

/// <summary>
/// The canonical control commands. Authorization context is required per command, not per transition:
/// PAUSE (any transition into PAUSED), RESUME (PAUSED to READY) and CANCEL (any transition into CANCELLED).
/// </summary>
public enum ControlCommand
{
    Pause,
    Resume,
    Cancel,
}