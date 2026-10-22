namespace Omi.Voice;

/// <summary>Where the voice runtime is in a conversation. One value, changed only by <see cref="VoiceStateMachine"/>.</summary>
public enum VoiceState
{
    /// <summary>Voice is off: no capture, no wake word, no push-to-talk.</summary>
    Disabled,

    /// <summary>The owner muted the microphone: capture is stopped, nothing is processed, push-to-talk is blocked.</summary>
    Muted,

    /// <summary>The owner put OMI to sleep: the wake word is still active, ordinary speech is ignored until it.</summary>
    Sleeping,

    /// <summary>Voice is on and idle, waiting for the wake word (or push-to-talk).</summary>
    WakeListening,

    /// <summary>A conversation is open and OMI waits for the owner to speak.</summary>
    Listening,

    /// <summary>The owner is speaking right now.</summary>
    SpeechDetected,

    /// <summary>An utterance ended and is being turned into text.</summary>
    Transcribing,

    /// <summary>The text is with the Brain.</summary>
    Thinking,

    /// <summary>OMI asked for a yes or no and waits for it.</summary>
    AwaitingApproval,

    /// <summary>OMI is speaking.</summary>
    Speaking,

    /// <summary>The owner spoke over OMI: speech was cut, the owner is now being heard.</summary>
    Interrupted,

    /// <summary>A component failed.</summary>
    Error,

    /// <summary>The runtime is restarting its audio path after a failure.</summary>
    Recovering,
}

/// <summary>What the owner asked the voice runtime to be.</summary>
public enum VoiceMode
{
    Off,
    Enabled,
    Sleep,
    Mute,
}

public enum ComponentHealth
{
    Ready,
    Degraded,
    Unavailable,
}

public enum DeviceHealth
{
    Connected,
    Missing,
}

public enum VoiceOverall
{
    Ready,
    Degraded,
    Disabled,
    Error,
}

/// <summary>The health of every part of the voice path. It never carries keys, device identifiers or audio.</summary>
public sealed record VoiceHealth(
    ComponentHealth WakeWord,
    ComponentHealth Vad,
    ComponentHealth Stt,
    ComponentHealth Tts,
    DeviceHealth Mic,
    DeviceHealth Speaker,
    VoiceOverall Overall)
{
    public static VoiceHealth Off { get; } = new(ComponentHealth.Unavailable, ComponentHealth.Ready, ComponentHealth.Unavailable, ComponentHealth.Unavailable,
        DeviceHealth.Missing, DeviceHealth.Missing, VoiceOverall.Disabled);
}

/// <summary>Sanitized latency measurements of the most recent turn, in milliseconds. -1 means not measured yet.</summary>
public sealed record VoiceMetrics(
    long WakeMs = -1,
    long SpeechEndMs = -1,
    long SttMs = -1,
    long BrainMs = -1,
    long TtsFirstAudioMs = -1,
    long TurnMs = -1,
    long BargeInMs = -1,
    int Turns = 0,
    int Interruptions = 0);

/// <summary>What a client may show: the state, the mode, the health and a short snippet of what was heard and answered.</summary>
public sealed record VoiceSnapshot(
    VoiceState State,
    VoiceMode Mode,
    VoiceHealth Health,
    VoiceMetrics Metrics,
    string WakePhrase,
    string? Heard,
    string? Said,
    string? Notice,
    bool MicActive,
    bool PushToTalk,
    string? Microphone,
    string? Speaker)
{
    public static VoiceSnapshot Off { get; } = new(
        VoiceState.Disabled, VoiceMode.Off, VoiceHealth.Off, new VoiceMetrics(), "Omi", null, null, null, false, false, null, null);
}

/// <summary>PCM16 mono audio the voice path handles. 16 kHz capture; playback clips carry their own rate.</summary>
public static class VoiceAudio
{
    public const int CaptureRate = 16_000;
    public const int FrameMilliseconds = 20;
    public const int FrameSamples = CaptureRate / 1000 * FrameMilliseconds;
    public const int FrameBytes = FrameSamples * 2;

    /// <summary>Normalized RMS (0..1) of a PCM16 little-endian buffer.</summary>
    public static double Rms(ReadOnlySpan<byte> pcm)
    {
        var samples = pcm.Length / 2;
        if (samples == 0)
        {
            return 0;
        }

        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            double value = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8));
            sum += value * value;
        }

        return Math.Sqrt(sum / samples) / 32768.0;
    }
}

/// <summary>A synthesized clip ready to play.</summary>
public sealed record AudioClip(byte[] Pcm, int SampleRate, int Channels = 1)
{
    public TimeSpan Duration => TimeSpan.FromSeconds(Pcm.Length / (2.0 * Channels * SampleRate));
}

/// <summary>Owner-adjustable behaviour of the voice path. Nothing here is a secret.</summary>
public sealed record VoiceSettings
{
    public VoiceMode Mode { get; init; } = VoiceMode.Off;

    public string WakePhrase { get; init; } = "Omi";

    public bool WakeWordEnabled { get; init; } = true;

    /// <summary>
    /// Other phrases that wake OMI from standby besides <see cref="WakePhrase"/>. The list is the one seam for more wake phrases
    /// (another language, the owner's own): see <see cref="WakePhrases"/>.
    /// </summary>
    public IReadOnlyList<string> WakeAliases { get; init; } = WakePhrases.DefaultAliases;

    /// <summary>"ar", "en" or "auto" (let the provider detect it).</summary>
    public string Language { get; init; } = "auto";

    /// <summary>0..1. Higher notices quieter speech (and more noise).</summary>
    public double VadSensitivity { get; init; } = 0.5;

    public string? Microphone { get; init; }

    public string? Speaker { get; init; }

    public double SpeechRate { get; init; } = 1.0;

    public double Volume { get; init; } = 1.0;

    public string? ArabicVoice { get; init; }

    public string? EnglishVoice { get; init; }

    public bool SpeakAcknowledgement { get; init; } = true;

    public bool ShowTranscript { get; init; } = true;

    /// <summary>
    /// Diagnostics only, off by default: also write each recognized transcript (and its character codes) to the runtime log, to find
    /// out exactly what a speech provider returned. Audio is never logged.
    /// </summary>
    public bool LogTranscripts { get; init; }
}

/// <summary>Timing and size limits of the voice path, in frames of <see cref="VoiceAudio.FrameMilliseconds"/>.</summary>
public sealed record VoiceLimits
{
    /// <summary>Silence that ends an utterance (600 ms).</summary>
    public int SilenceFrames { get; init; } = 30;

    /// <summary>Speech shorter than this is noise (200 ms).</summary>
    public int MinSpeechFrames { get; init; } = 10;

    /// <summary>The longest utterance that is kept (20 s).</summary>
    public int MaxUtteranceFrames { get; init; } = 1_000;

    /// <summary>Loud frames in a row that start speech (60 ms).</summary>
    public int StartFrames { get; init; } = 3;

    /// <summary>Audio kept from before speech was recognized (200 ms).</summary>
    public int PreRollFrames { get; init; } = 10;

    /// <summary>How long an open conversation waits for the owner before going back to the wake word (7 s).</summary>
    public int ListenTimeoutFrames { get; init; } = 350;

    /// <summary>Ignored time after OMI stops speaking so its own echo is not heard (300 ms).</summary>
    public int PostSpeechCooldownFrames { get; init; } = 15;

    /// <summary>A second wake word inside this window is ignored (1.5 s).</summary>
    public int WakeRefractoryFrames { get; init; } = 75;

    /// <summary>Sustained owner speech over playback that counts as an interruption (200 ms).</summary>
    public int BargeInFrames { get; init; } = 10;

    /// <summary>The start of playback (800 ms) during which the microphone only hears OMI own voice: no barge-in, echo is measured.</summary>
    public int BargeInGraceFrames { get; init; } = 40;

    /// <summary>The most captured frames that may wait for the loop. Beyond it the oldest are dropped, never memory grown.</summary>
    public int MaxQueuedFrames { get; init; } = 250;

    /// <summary>The longest push-to-talk recording (20 s).</summary>
    public int MaxPushToTalkFrames { get; init; } = 1_000;

    /// <summary>How long a spoken yes or no is waited for (15 s).</summary>
    public int ApprovalTimeoutFrames { get; init; } = 750;

    /// <summary>The longest reply that is read aloud before it is summarized.</summary>
    public int MaxSpokenCharacters { get; init; } = 220;
}
