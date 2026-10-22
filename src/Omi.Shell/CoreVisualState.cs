namespace Omi.Shell;

/// <summary>
/// The visual states the OMI Core can be drawn in. They are a presentation of the runtime's <see cref="OrbState"/>, never a
/// second source of truth: the Core is never told what to show, it is told what the runtime is doing. The desktop maps these onto
/// colours and motion; nothing here executes anything.
/// </summary>
public enum CoreVisualState
{
    /// <summary>The runtime is connected and nothing is being asked of it.</summary>
    Idle,

    /// <summary>The microphone is open and audio is arriving.</summary>
    Listening,

    /// <summary>Transcription or inference is running.</summary>
    Thinking,

    /// <summary>A capability is being executed.</summary>
    Executing,

    /// <summary>Speech output is being emitted.</summary>
    Speaking,

    /// <summary>Work is stopped until the owner approves it.</summary>
    WaitingApproval,

    /// <summary>Something failed.</summary>
    Error,

    /// <summary>The runtime host cannot be reached.</summary>
    Offline,
}

/// <summary>Maps the runtime's own state onto the visual state of the Core.</summary>
public static class CoreVisualStates
{
    /// <summary>
    /// The single mapping used by the whole shell. Transcribing is shown as thinking (it is inference), and everything the runtime
    /// does not report as busy is shown as idle.
    /// </summary>
    public static CoreVisualState Map(OrbState state) => state switch
    {
        OrbState.Offline => CoreVisualState.Offline,
        OrbState.Listening => CoreVisualState.Listening,
        OrbState.Transcribing => CoreVisualState.Thinking,
        OrbState.Thinking => CoreVisualState.Thinking,
        OrbState.Executing => CoreVisualState.Executing,
        OrbState.Speaking => CoreVisualState.Speaking,
        OrbState.WaitingApproval => CoreVisualState.WaitingApproval,
        OrbState.Error => CoreVisualState.Error,
        _ => CoreVisualState.Idle,
    };
}
