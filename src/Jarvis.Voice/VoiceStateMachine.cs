namespace Jarvis.Voice;

/// <summary>Everything that can move the voice runtime from one state to another.</summary>
public enum VoiceTrigger
{
    Enable,
    Disable,
    Sleep,
    WakeUp,
    Mute,
    Unmute,
    WakeDetected,
    PushToTalkStart,
    ListenTimeout,
    SpeechStarted,
    SpeechEnded,
    SpeechDiscarded,
    TranscriptReady,
    TranscriptEmpty,
    SttFailed,
    ApprovalNeeded,
    ApprovalAnswered,
    ApprovalStillOpen,
    ApprovalClosed,
    ReplyReady,
    ReplySilent,
    SpeakStarted,
    SpeakFinished,
    StopSpeaking,
    BargeIn,
    Resume,
    Fault,
    Recover,
    Recovered,
}

/// <summary>
/// The whole voice state machine as one explicit table. A trigger that has no transition from the current state is refused and the
/// state is left alone: nothing is inferred from flags, and the same sequence of triggers always gives the same sequence of states.
/// </summary>
public sealed class VoiceStateMachine
{
    private static readonly Dictionary<(VoiceState From, VoiceTrigger Trigger), VoiceState> Table = Build();

    public VoiceState State { get; private set; } = VoiceState.Disabled;

    /// <summary>Applies a trigger. False (and no change) if the current state has no such transition.</summary>
    public bool TryApply(VoiceTrigger trigger, out VoiceState previous)
    {
        previous = State;
        if (!Table.TryGetValue((State, trigger), out var next))
        {
            return false;
        }

        State = next;
        return true;
    }

    public static bool CanApply(VoiceState from, VoiceTrigger trigger) => Table.ContainsKey((from, trigger));

    public static VoiceState? Next(VoiceState from, VoiceTrigger trigger) => Table.TryGetValue((from, trigger), out var next) ? next : null;

    private static Dictionary<(VoiceState, VoiceTrigger), VoiceState> Build()
    {
        var t = new Dictionary<(VoiceState, VoiceTrigger), VoiceState>();
        void Add(VoiceState from, VoiceTrigger trigger, VoiceState to) => t[(from, trigger)] = to;

        // Turning voice off, muting, sleeping and a fault work from every state that is not itself the target.
        foreach (var state in Enum.GetValues<VoiceState>())
        {
            if (state != VoiceState.Disabled)
            {
                Add(state, VoiceTrigger.Disable, VoiceState.Disabled);
                Add(state, VoiceTrigger.Fault, VoiceState.Error);
            }

            if (state is not (VoiceState.Disabled or VoiceState.Muted))
            {
                Add(state, VoiceTrigger.Mute, VoiceState.Muted);
            }

            if (state is not (VoiceState.Disabled or VoiceState.Muted or VoiceState.Error or VoiceState.Recovering))
            {
                Add(state, VoiceTrigger.Sleep, VoiceState.Sleeping);
            }
        }

        Add(VoiceState.Disabled, VoiceTrigger.Enable, VoiceState.WakeListening);
        Add(VoiceState.Disabled, VoiceTrigger.Mute, VoiceState.Muted);
        Add(VoiceState.Muted, VoiceTrigger.Unmute, VoiceState.WakeListening);
        Add(VoiceState.Sleeping, VoiceTrigger.WakeUp, VoiceState.WakeListening);
        Add(VoiceState.Sleeping, VoiceTrigger.Enable, VoiceState.WakeListening);

        // Waiting for the owner.
        foreach (var idle in new[] { VoiceState.Sleeping, VoiceState.WakeListening })
        {
            Add(idle, VoiceTrigger.WakeDetected, VoiceState.Listening);
            Add(idle, VoiceTrigger.PushToTalkStart, VoiceState.SpeechDetected);
        }

        // A conversation.
        Add(VoiceState.Listening, VoiceTrigger.SpeechStarted, VoiceState.SpeechDetected);
        Add(VoiceState.Listening, VoiceTrigger.PushToTalkStart, VoiceState.SpeechDetected);
        Add(VoiceState.Listening, VoiceTrigger.ListenTimeout, VoiceState.WakeListening);
        Add(VoiceState.Listening, VoiceTrigger.SpeakStarted, VoiceState.Speaking);
        Add(VoiceState.SpeechDetected, VoiceTrigger.SpeechEnded, VoiceState.Transcribing);
        Add(VoiceState.SpeechDetected, VoiceTrigger.SpeechDiscarded, VoiceState.Listening);
        Add(VoiceState.Transcribing, VoiceTrigger.TranscriptReady, VoiceState.Thinking);
        Add(VoiceState.Transcribing, VoiceTrigger.TranscriptEmpty, VoiceState.Listening);
        Add(VoiceState.Transcribing, VoiceTrigger.SttFailed, VoiceState.Listening);
        Add(VoiceState.Transcribing, VoiceTrigger.ApprovalAnswered, VoiceState.Thinking);
        Add(VoiceState.Transcribing, VoiceTrigger.ApprovalStillOpen, VoiceState.AwaitingApproval);
        Add(VoiceState.Transcribing, VoiceTrigger.SpeakStarted, VoiceState.Speaking);
        Add(VoiceState.Transcribing, VoiceTrigger.StopSpeaking, VoiceState.Listening);
        Add(VoiceState.Transcribing, VoiceTrigger.Sleep, VoiceState.Sleeping);

        // The Brain.
        Add(VoiceState.Thinking, VoiceTrigger.ApprovalNeeded, VoiceState.AwaitingApproval);
        Add(VoiceState.Thinking, VoiceTrigger.ReplyReady, VoiceState.Speaking);
        Add(VoiceState.Thinking, VoiceTrigger.SpeakStarted, VoiceState.Speaking);
        Add(VoiceState.Thinking, VoiceTrigger.ReplySilent, VoiceState.Listening);
        Add(VoiceState.Thinking, VoiceTrigger.SpeechStarted, VoiceState.SpeechDetected);
        Add(VoiceState.AwaitingApproval, VoiceTrigger.ApprovalClosed, VoiceState.Thinking);
        Add(VoiceState.AwaitingApproval, VoiceTrigger.SpeechStarted, VoiceState.SpeechDetected);
        Add(VoiceState.AwaitingApproval, VoiceTrigger.SpeakStarted, VoiceState.Speaking);
        Add(VoiceState.AwaitingApproval, VoiceTrigger.ReplySilent, VoiceState.Listening);

        // Speaking and interruption.
        Add(VoiceState.Speaking, VoiceTrigger.SpeakFinished, VoiceState.Listening);
        Add(VoiceState.Speaking, VoiceTrigger.StopSpeaking, VoiceState.Listening);
        Add(VoiceState.Speaking, VoiceTrigger.BargeIn, VoiceState.Interrupted);
        Add(VoiceState.Speaking, VoiceTrigger.ApprovalNeeded, VoiceState.AwaitingApproval);
        Add(VoiceState.Interrupted, VoiceTrigger.Resume, VoiceState.SpeechDetected);
        Add(VoiceState.Interrupted, VoiceTrigger.SpeakFinished, VoiceState.Listening);

        // Failure and recovery.
        Add(VoiceState.Error, VoiceTrigger.Recover, VoiceState.Recovering);
        Add(VoiceState.Recovering, VoiceTrigger.Recovered, VoiceState.WakeListening);
        Add(VoiceState.Recovering, VoiceTrigger.Fault, VoiceState.Error);
        return t;
    }
}
