using Omi.Voice;

namespace Omi.Infrastructure.Voice;

/// <summary>
/// Reads voice settings from the process environment first, then the user and machine environment of Windows. A runtime that was
/// started before the owner set a variable (or from a launcher with an older environment) therefore still finds it, with no restart.
/// Only the voice variables are read this way.
/// </summary>
public static class VoiceEnvironment
{
    public static Func<string, string?> Layered(Func<string, string?> processEnvironment) => name =>
    {
        if (processEnvironment(name) is { Length: > 0 } fromProcess)
        {
            return fromProcess;
        }

        foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            try
            {
                if (Environment.GetEnvironmentVariable(name, target) is { Length: > 0 } value)
                {
                    return value;
                }
            }
            catch (Exception failure) when (failure is System.Security.SecurityException or PlatformNotSupportedException)
            {
            }
        }

        return null;
    };
}

/// <summary>
/// Speech to text whose provider and configuration are read again on every call, so a key added while the runtime runs is picked up
/// at once and the provider can be swapped by configuration alone. Its health follows the current configuration.
/// </summary>
public sealed class ConfiguredSttProvider(Func<VoiceProviderSettings> settings, HttpClient http) : ISttProvider, IFileSttProvider
{
    private readonly object _gate = new();
    private (VoiceProviderSettings Settings, ISttProvider Provider)? _current;

    public string Name => settings().SttProvider;

    public ComponentHealth Health => Resolve().Health;

    /// <summary>Provider, model and whether a key is present. Never the key.</summary>
    public string Describe()
    {
        var current = settings();
        return current.SttProvider == VoiceProviderSettings.ElevenLabsName
            ? $"elevenlabs/{current.ElevenLabs.SttModel}, key {(current.ElevenLabs.IsConfigured ? "present" : "missing")}"
            : $"{current.Stt.Name}/{current.Stt.Model}, key {(current.Stt.IsConfigured ? "present" : "missing")}";
    }

    public Task<SttResult> TranscribeAsync(byte[] pcm16Mono16k, SttOptions options, CancellationToken cancellationToken) =>
        Resolve().TranscribeAsync(pcm16Mono16k, options, cancellationToken);

    public Task<SttResult> TranscribeFileAsync(byte[] audio, string fileName, string contentType, SttOptions options, CancellationToken cancellationToken) =>
        Resolve() is IFileSttProvider file
            ? file.TranscribeFileAsync(audio, fileName, contentType, options, cancellationToken)
            : throw new VoiceProviderException(VoiceFailureKind.UnsupportedAudio, "This speech provider cannot read audio files.");

    private ISttProvider Resolve()
    {
        var current = settings();
        lock (_gate)
        {
            if (_current is { } known && known.Settings == current)
            {
                return known.Provider;
            }

            ISttProvider provider = current.SttProvider == VoiceProviderSettings.ElevenLabsName
                ? new ElevenLabsSttProvider(http, current.ElevenLabs)
                : new OpenAiCompatibleSttProvider(http, current.Stt);
            _current = (current, provider);
            return provider;
        }
    }
}

/// <summary>Text to speech with the same live configuration and provider choice.</summary>
public sealed class ConfiguredTtsProvider(Func<VoiceProviderSettings> settings, HttpClient http) : ITtsProvider
{
    private readonly object _gate = new();
    private (VoiceProviderSettings Settings, ITtsProvider Provider)? _current;

    public string Name => settings().TtsProvider;

    public ComponentHealth Health => Resolve().Health;

    public string Describe()
    {
        var current = settings();
        if (current.TtsProvider == VoiceProviderSettings.WindowsName)
        {
            return "windows voice (offline)";
        }

        return current.TtsProvider == VoiceProviderSettings.ElevenLabsName
            ? $"elevenlabs/{current.ElevenLabs.TtsModel} ({current.ElevenLabs.OutputFormat}), voice {(current.ElevenLabs.VoiceConfigured ? "configured" : "built-in default")}, key {(current.ElevenLabs.IsConfigured ? "present" : "missing")}"
            : $"{current.Tts.Name}/{current.TtsModelEnglish}, key {(current.Tts.IsConfigured ? "present" : "missing")}";
    }

    public Task<AudioClip> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken) =>
        Resolve().SynthesizeAsync(text, options, cancellationToken);

    private static readonly TimeSpan LocalDeadline = TimeSpan.FromSeconds(20);

    private static bool IsLoopback(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase));

    private ITtsProvider Resolve()
    {
        var current = settings();
        lock (_gate)
        {
            if (_current is { } known && known.Settings == current)
            {
                return known.Provider;
            }

            ITtsProvider provider = current.TtsProvider switch
            {
                VoiceProviderSettings.WindowsName => new WindowsTtsProvider(),
                VoiceProviderSettings.ElevenLabsName => new ElevenLabsTtsProvider(http, current.ElevenLabs),
                // A voice server on this machine may be stopped or too slow for this PC: the Windows voice is the safety net.
                _ when IsLoopback(current.Tts.BaseUrl) => new LocalFirstTtsProvider(new OpenAiCompatibleTtsProvider(http, current), new WindowsTtsProvider(), LocalDeadline),
                _ => new OpenAiCompatibleTtsProvider(http, current),
            };
            _current = (current, provider);
            return provider;
        }
    }
}
