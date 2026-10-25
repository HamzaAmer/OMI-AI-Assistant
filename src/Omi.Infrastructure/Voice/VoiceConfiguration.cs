using Omi.Voice;

namespace Omi.Infrastructure.Voice;

/// <summary>One cloud speech endpoint. Voice keys are separate from the text AI providers: nothing here reads a text-provider key.</summary>
public sealed record VoiceEndpoint(string Name, string BaseUrl, string ApiKey, string Model)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>ElevenLabs account settings. The key is never logged, shown or sent anywhere but the ElevenLabs request header.</summary>
public sealed record ElevenLabsSettings(
    string ApiKey,
    string BaseUrl,
    string VoiceId,
    string TtsModel,
    string SttModel,
    string OutputFormat,
    bool VoiceConfigured = false)
{
    public const string DefaultBaseUrl = "https://api.elevenlabs.io";

    /// <summary>A public premade voice, used only when the owner has not chosen one. Any ElevenLabs voice speaks Arabic with a multilingual model.</summary>
    public const string DefaultVoiceId = "21m00Tcm4TlvDq8ikWAM";

    public const string DefaultTtsModel = "eleven_flash_v2_5";
    /// <summary>The current file speech-to-text model (scribe_v1 was removed by ElevenLabs). Overridable with ELEVENLABS_STT_MODEL.</summary>
    public const string DefaultSttModel = "scribe_v2";
    public const string DefaultOutputFormat = "pcm_24000";

    /// <summary>The raw PCM output formats the playback path can play without a codec: format name to sample rate.</summary>
    public static readonly IReadOnlyDictionary<string, int> PcmFormats = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["pcm_16000"] = 16_000,
        ["pcm_22050"] = 22_050,
        ["pcm_24000"] = 24_000,
        ["pcm_44100"] = 44_100,
    };

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);

    public int SampleRate => PcmFormats.TryGetValue(OutputFormat, out var rate) ? rate : 24_000;

    public static ElevenLabsSettings Load(Func<string, string?> env)
    {
        string? Get(string name) => env(name) is { Length: > 0 } value ? value.Trim() : null;
        var format = Get("ELEVENLABS_TTS_FORMAT") ?? DefaultOutputFormat;
        return new ElevenLabsSettings(
            Get("ELEVENLABS_API_KEY") ?? string.Empty,
            (Get("ELEVENLABS_BASE_URL") ?? DefaultBaseUrl).TrimEnd('/'),
            Get("ELEVENLABS_VOICE_ID") ?? DefaultVoiceId,
            Get("ELEVENLABS_TTS_MODEL") ?? DefaultTtsModel,
            Get("ELEVENLABS_STT_MODEL") ?? DefaultSttModel,
            PcmFormats.ContainsKey(format) ? format : DefaultOutputFormat,
            Get("ELEVENLABS_VOICE_ID") is not null);
    }
}

/// <summary>
/// The voice provider configuration, read only from environment variables of its own. Speech to text and text to speech are chosen
/// independently by name ("elevenlabs" today, "openai-compatible" for any OpenAI-style endpoint such as a future local server), so a
/// provider can be replaced without touching the voice runtime. Without a key a provider is simply unconfigured and voice reports it;
/// the rest of OMI is unaffected.
/// </summary>
public sealed record VoiceProviderSettings(
    string SttProvider,
    string TtsProvider,
    ElevenLabsSettings ElevenLabs,
    VoiceEndpoint Stt,
    VoiceEndpoint Tts,
    string TtsModelArabic,
    string TtsModelEnglish,
    string VoiceArabic,
    string VoiceEnglish)
{
    public const string ElevenLabsName = "elevenlabs";
    public const string OpenAiCompatibleName = "openai-compatible";
    public const string WindowsName = "windows";
    public const string DefaultBaseUrl = "https://api.groq.com/openai/v1";

    public static VoiceProviderSettings Load(Func<string, string?> env)
    {
        string? Get(string name) => env(name) is { Length: > 0 } value ? value : null;
        var shared = Get("OMI_VOICE_API_KEY");
        var baseUrl = Get("OMI_VOICE_BASE_URL") ?? DefaultBaseUrl;
        var stt = new VoiceEndpoint(
            OpenAiCompatibleName,
            (Get("OMI_VOICE_STT_BASE_URL") ?? baseUrl).TrimEnd('/'),
            Get("OMI_VOICE_STT_API_KEY") ?? shared ?? string.Empty,
            Get("OMI_VOICE_STT_MODEL") ?? "whisper-large-v3-turbo");
        var tts = new VoiceEndpoint(
            OpenAiCompatibleName,
            (Get("OMI_VOICE_TTS_BASE_URL") ?? baseUrl).TrimEnd('/'),
            Get("OMI_VOICE_TTS_API_KEY") ?? shared ?? string.Empty,
            Get("OMI_VOICE_TTS_MODEL_EN") ?? "canopylabs/orpheus-v1-english");
        return new VoiceProviderSettings(
            Normalize(Get("OMI_VOICE_STT_PROVIDER")),
            NormalizeTts(Get("OMI_VOICE_TTS_PROVIDER")),
            ElevenLabsSettings.Load(env),
            stt,
            tts,
            Get("OMI_VOICE_TTS_MODEL_AR") ?? "canopylabs/orpheus-arabic-saudi",
            Get("OMI_VOICE_TTS_MODEL_EN") ?? "canopylabs/orpheus-v1-english",
            Get("OMI_VOICE_TTS_VOICE_AR") ?? "abdullah",
            Get("OMI_VOICE_TTS_VOICE_EN") ?? "autumn");
    }

    // The Windows voice (offline, no key) is a text-to-speech choice only.
    private static string NormalizeTts(string? name) => name?.Trim().ToLowerInvariant() is "windows" or "system" or "sapi" ? WindowsName : Normalize(name);

    // ElevenLabs is the default; anything that is not a known provider name also means the default.
    private static string Normalize(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "openai-compatible" or "openai" or "groq" or "local" => OpenAiCompatibleName,
        _ => ElevenLabsName,
    };
}

/// <summary>Owner-adjustable, non-secret voice settings kept as a small JSON file in the OMI data folder.</summary>
public static class VoiceSettingsStore
{
    private const string FileName = "voice.json";

    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static VoiceSettings Load(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, FileName);
            if (File.Exists(path) && new FileInfo(path).Length < 16_384)
            {
                return CarryOver(System.Text.Json.JsonSerializer.Deserialize<VoiceSettings>(File.ReadAllText(path), Json) ?? new VoiceSettings());
            }
        }
        catch (Exception failure) when (failure is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            // A damaged settings file is replaced by the defaults, never an error.
        }

        return new VoiceSettings();
    }

    /// <summary>
    /// Settings saved under the previous product name carry its wake words ("Jarvis", "Hey Jarvis"). They become the new name's, so the
    /// assistant wakes to its current name; anything the owner chose for themselves is kept as it is.
    /// </summary>
    internal static VoiceSettings CarryOver(VoiceSettings settings) => settings with
    {
        WakePhrase = string.Equals(settings.WakePhrase, "Jarvis", StringComparison.OrdinalIgnoreCase) ? new VoiceSettings().WakePhrase : settings.WakePhrase,
        WakeAliases = [.. settings.WakeAliases.Select(a => string.Equals(a, "Hey Jarvis", StringComparison.OrdinalIgnoreCase) ? "Hey Omi" : a).Distinct(StringComparer.OrdinalIgnoreCase)],
    };

    public static void Save(string dataDirectory, VoiceSettings settings)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);

            // Written whole to a temp name and moved over the real file: a reader (or a crash) never sees a half-written file, which
            // would be read as "defaults" and silently turn the owner voice mode off.
            var path = Path.Combine(dataDirectory, FileName);
            var temp = path + "." + Environment.CurrentManagedThreadId + ".tmp";
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(settings, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // Settings are a convenience: failing to save never breaks voice.
        }
    }
}
