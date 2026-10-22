namespace Omi.Voice;

/// <summary>The microphone. Frames are 20 ms of PCM16 mono at 16 kHz and arrive on a thread of the implementation.</summary>
public interface IAudioInput : IDisposable
{
    bool IsCapturing { get; }

    /// <summary>The names of the capture devices that exist now.</summary>
    IReadOnlyList<string> Devices();

    /// <summary>The device in use, or null for the system default.</summary>
    string? DeviceName { get; }

    event Action<byte[]>? Frame;

    /// <summary>The device vanished or failed while capturing.</summary>
    event Action? Lost;

    /// <summary>Starts capture on the named device (null: the default). Returns false if there is no usable device.</summary>
    bool Start(string? device);

    void Stop();
}

/// <summary>The speaker. Playback is cancellable at any moment and reports how loud it currently is, so the mic can tell echo from the owner.</summary>
public interface IAudioOutput : IDisposable
{
    IReadOnlyList<string> Devices();

    string? DeviceName { get; }

    bool IsAvailable { get; }

    /// <summary>The recent playback level (0..1), 0 when nothing plays.</summary>
    double Level { get; }

    event Action? Lost;

    void Select(string? device);

    /// <summary>Plays the clip. Completes true when it finished and false when it was stopped.</summary>
    Task<bool> PlayAsync(AudioClip clip, double volume, CancellationToken cancellationToken);

    /// <summary>Stops playback at once.</summary>
    void Stop();
}

public enum VadEvent
{
    None,
    SpeechStart,
    SpeechEnd,
    Discarded,
}

/// <summary>What the VAD saw in one frame. <see cref="Segment"/> is set on SpeechEnd and belongs to the caller.</summary>
public sealed record VadResult(VadEvent Event, double Level, bool InSpeech, byte[]? Segment = null, bool TooLong = false, int Frames = 0);

/// <summary>Voice activity detection: lightweight, local, frame by frame.</summary>
public interface IVadProvider
{
    ComponentHealth Health { get; }

    /// <summary>Processes one frame. <paramref name="gate"/> is a level the frame must exceed to count as speech (playback echo).</summary>
    VadResult Process(ReadOnlySpan<byte> frame, double gate);

    /// <summary>Forgets any utterance in progress (the audio is cleared).</summary>
    void Reset();

    void Configure(double sensitivity);
}

public sealed record WakeResult(bool Detected, double Confidence);

/// <summary>Decides whether a short utterance was the wake phrase. It never sends audio off the machine.</summary>
public interface IWakeWordProvider
{
    string Name { get; }

    ComponentHealth Health { get; }

    string Phrase { get; }

    Task<WakeResult> DetectAsync(byte[] segment, CancellationToken cancellationToken);

    void Configure(string phrase);

    /// <summary>The other phrases that also wake OMI (see <see cref="WakePhrases"/>). A provider that only knows one phrase may ignore them.</summary>
    void ConfigureAliases(IReadOnlyList<string> aliases)
    {
    }
}

public sealed record SttOptions(string Language);

public sealed record SttResult(string Text, string? Language, double? Confidence = null);

/// <summary>
/// Why a speech provider call failed. It is decided from the transport and the HTTP status, never from provider text, so the voice
/// runtime can answer in its own provider-neutral words and a future provider needs no change here.
/// </summary>
public enum VoiceFailureKind
{
    Unknown,
    ConfigurationMissing,
    AuthenticationFailed,

    /// <summary>The key is valid but not allowed to use this service (a restricted key without the speech permission).</summary>
    PermissionMissing,

    /// <summary>The account has no credit or quota left.</summary>
    QuotaExceeded,
    RateLimited,
    Timeout,
    NetworkUnavailable,
    ProviderUnavailable,
    InvalidResponse,
    UnsupportedAudio,
    DeviceUnavailable,
}

public class VoiceProviderException : Exception
{
    public VoiceProviderException(string message, bool permanent = false, Exception? inner = null)
        : base(message, inner)
    {
        Kind = permanent ? VoiceFailureKind.AuthenticationFailed : VoiceFailureKind.Unknown;
    }

    public VoiceProviderException(VoiceFailureKind kind, string message, int? status = null, Exception? inner = null, string? reason = null)
        : base(message, inner)
    {
        Kind = kind;
        Status = status;
        Reason = reason;
    }

    /// <summary>
    /// The provider's own short machine code for the refusal (for example "missing_permissions"), kept only when it is a plain
    /// lowercase code. Never free text: it is safe to log and is never shown to the owner as provider wording.
    /// </summary>
    public string? Reason { get; }

    public VoiceFailureKind Kind { get; }

    /// <summary>The HTTP status when the provider answered, for sanitized diagnostics only.</summary>
    public int? Status { get; }

    /// <summary>The provider will not work until the owner changes something (no key, bad key).</summary>
    public bool Permanent => Kind is VoiceFailureKind.ConfigurationMissing or VoiceFailureKind.AuthenticationFailed or VoiceFailureKind.PermissionMissing;
}

/// <summary>The sentences the owner may see or hear about a voice failure, and the sanitized line for the log. No provider wording.</summary>
public static class VoiceFailureText
{
    public static VoiceFailureKind KindOf(Exception failure) => failure is VoiceProviderException provider ? provider.Kind : VoiceFailureKind.Unknown;

    /// <summary>The provider-neutral sentence for a voice failure. <paramref name="stage"/> is "stt" or "tts" (or null) for precision.</summary>
    public static string Owner(Exception failure, bool arabic, string? stage = null)
    {
        var listening = stage == "stt";
        var speaking = stage == "tts";
        return KindOf(failure) switch
        {
            VoiceFailureKind.ConfigurationMissing => arabic ? "الصوت غير مضبوط بعد." : "Voice is not set up yet.",
            VoiceFailureKind.DeviceUnavailable => arabic ? "ما لقيتش جهاز صوت شغال." : "No working audio device was found.",
            VoiceFailureKind.AuthenticationFailed => arabic
                ? "مفتاح الصوت مرفوض. تأكد من مفتاح مزوّد الصوت."
                : "The voice API key was rejected. Check the voice provider key.",
            VoiceFailureKind.PermissionMissing => listening
                ? (arabic ? "مفتاح الصوت ما عندوش صلاحية Speech to Text. فعّلها في إعدادات المفتاح." : "The voice key lacks the Speech to Text permission. Enable it in the key settings.")
                : speaking
                    ? (arabic ? "مفتاح الصوت ما عندوش صلاحية Text to Speech. فعّلها في إعدادات المفتاح." : "The voice key lacks the Text to Speech permission. Enable it in the key settings.")
                    : (arabic ? "مفتاح الصوت ينقصه صلاحيات. فعّلها في إعدادات المفتاح." : "The voice key lacks permissions. Enable them in the key settings."),
            VoiceFailureKind.QuotaExceeded => arabic ? "رصيد خدمة الصوت انتهى." : "The voice service credit is used up.",
            VoiceFailureKind.NetworkUnavailable => arabic ? "ما قدرتش أوصل لخدمة الصوت (الاتصال)." : "Could not reach the voice service (network).",
            _ => arabic ? "الصوت غير متاح حالياً. جرب مرة ثانية بعد شوية." : "Voice is unavailable right now. Please try again in a moment.",
        };
    }

    /// <summary>True when speaking the failure aloud is pointless because the same credentials gate speech output.</summary>
    public static bool IsAccountProblem(Exception failure) =>
        KindOf(failure) is VoiceFailureKind.ConfigurationMissing or VoiceFailureKind.AuthenticationFailed
            or VoiceFailureKind.PermissionMissing or VoiceFailureKind.QuotaExceeded;

    /// <summary>"Category" or "Category 429": never a message, a key, a transcript or audio.</summary>
    public static string Log(Exception failure) => failure is VoiceProviderException { Status: { } status } provider
        ? provider.Kind + " " + status + (provider.Reason is { Length: > 0 } reason ? " " + reason : string.Empty)
        : KindOf(failure) == VoiceFailureKind.Unknown ? failure.GetType().Name : KindOf(failure).ToString();
}

/// <summary>Speech to text. Streaming providers may implement <see cref="IStreamingSttProvider"/> as well.</summary>
public interface ISttProvider
{
    string Name { get; }

    ComponentHealth Health { get; }

    Task<SttResult> TranscribeAsync(byte[] pcm16Mono16k, SttOptions options, CancellationToken cancellationToken);
}

/// <summary>Optional capability: partial transcripts while the owner is still speaking.</summary>
public interface IStreamingSttProvider : ISttProvider
{
    event Action<string>? Partial;
}

public sealed record TtsOptions(string Language, string? Voice, double Rate);

/// <summary>Text to speech.</summary>
public interface ITtsProvider
{
    string Name { get; }

    ComponentHealth Health { get; }

    Task<AudioClip> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken);
}

/// <summary>What the voice runtime needs from the Brain: run one owner turn and report what to say.</summary>
public interface IVoiceBrainPort
{
    Task<VoiceTurnResult> RunTurnAsync(string text, CancellationToken cancellationToken);
}

/// <summary>One finished turn. <see cref="Text"/> is the full reply (the voice shapes it); <see cref="Failed"/> is an honest failure.</summary>
public sealed record VoiceTurnResult(string Text, bool Failed, string Route);

/// <summary>A pending approval as the voice runtime sees it.</summary>
public sealed record VoiceApproval(string Id, string Summary, bool FromVoice);

/// <summary>The approval authority shared with Desktop and Telegram. A voice decision uses the very same one-time decision.</summary>
public interface IVoiceApprovals
{
    event Action<VoiceApproval>? Raised;

    event Action<string>? Resolved;

    IReadOnlyList<VoiceApproval> Pending();

    bool Decide(string id, bool approve);
}
