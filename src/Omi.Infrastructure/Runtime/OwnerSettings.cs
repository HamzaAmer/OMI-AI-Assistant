using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Omi.Infrastructure.Runtime;

/// <summary>
/// One owner setting OMI understands: the name it is read by, how the Settings page shows it, and whether it is a secret. A
/// <paramref name="Hidden"/> setting is written by OMI itself (the Google grant after "Connect"), never typed: the page does not list it,
/// but it is kept, encrypted and backed up like the others.
/// </summary>
public sealed record OwnerSetting(string Name, string Label, string Group, bool Secret, bool Hidden = false);

/// <summary>
/// The owner's keys, tokens and account settings, entered on the Settings page instead of as Windows environment variables. They are
/// kept in one file in the data directory, encrypted with Windows DPAPI for the current user (so the file is useless on another
/// account or machine; moving goes through an encrypted backup). At process start they are applied to the process environment, where
/// every part of OMI already reads them, and a value saved here wins over an environment variable of the same name. Only names in
/// <see cref="Catalog"/> are stored or applied: nothing else (a PATH, a proxy) can be set through this file.
/// </summary>
public static class OwnerSettings
{
    public const string FileName = "settings.protected";
    public const int MaxValueLength = 4096;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("OMI.OwnerSettings.v1");

    public static IReadOnlyList<OwnerSetting> Catalog { get; } =
    [
        new("GROQ_API_KEY", "Groq API key", "AI providers", Secret: true),
        new("GEMINI_API_KEY", "Gemini API key", "AI providers", Secret: true),
        new("OPENROUTER_API_KEY", "OpenRouter API key", "AI providers", Secret: true),
        new("CEREBRAS_API_KEY", "Cerebras API key", "AI providers", Secret: true),
        new("CLOUDFLARE_ACCOUNT_ID", "Cloudflare account id", "AI providers", Secret: false),
        new("CLOUDFLARE_API_TOKEN", "Cloudflare API token", "AI providers", Secret: true),
        new("OMI_LLM_MODEL", "Preferred model (optional)", "AI providers", Secret: false),
        new("OMI_TELEGRAM_BOT_TOKEN", "Telegram bot token", "Telegram", Secret: true),
        new("OMI_TELEGRAM_ALLOWED_USER_ID", "Your Telegram user id", "Telegram", Secret: false),
        new("ELEVENLABS_API_KEY", "ElevenLabs API key (speech in and out)", "Voice", Secret: true),
        new("OMI_VOICE_API_KEY", "Voice API key (OpenAI-compatible service)", "Voice", Secret: true),
        new("TAVILY_API_KEY", "Tavily API key (web search)", "Web", Secret: true),
        new("OMI_DEFAULT_CITY", "Default city for the weather", "Web", Secret: false),
        new("OMI_GOOGLE_CLIENT_ID", "Google OAuth client ID (Desktop app)", "Google", Secret: false),
        new("OMI_GOOGLE_CLIENT_SECRET", "Google OAuth client secret", "Google", Secret: true),
        new("OMI_GOOGLE_REFRESH_TOKEN", "Google access grant", "Google", Secret: true, Hidden: true),
        new("OMI_GOOGLE_ACCOUNT", "Connected Google account", "Google", Secret: false, Hidden: true),
        new("OMI_GOOGLE_SCOPES", "Google permissions granted", "Google", Secret: false, Hidden: true),
    ];

    public static bool IsKnown(string name) => Catalog.Any(s => s.Name == name);

    public static bool IsValidValue(string? value) =>
        value is { Length: > 0 and <= MaxValueLength } && !value.Any(char.IsControl) && value.Trim().Length == value.Length;

    /// <summary>The saved settings (known names only). A missing, damaged or foreign file reads as empty, never as an error.</summary>
    public static IReadOnlyDictionary<string, string> Load(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, FileName);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024)
            {
                return new Dictionary<string, string>();
            }

            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? [];
            return values.Where(p => IsKnown(p.Key) && IsValidValue(p.Value)).ToDictionary(p => p.Key, p => p.Value);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    /// <summary>Replaces the saved settings with <paramref name="values"/> (unknown names and invalid values are dropped). Written whole, then moved over the old file.</summary>
    public static void Save(string dataDirectory, IReadOnlyDictionary<string, string> values)
    {
        Directory.CreateDirectory(dataDirectory);
        var kept = values.Where(p => IsKnown(p.Key) && IsValidValue(p.Value)).ToDictionary(p => p.Key, p => p.Value);
        var plain = JsonSerializer.SerializeToUtf8Bytes(kept);
        var path = Path.Combine(dataDirectory, FileName);
        var temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>
    /// Puts every saved setting into this process's environment (a saved value wins). Returns how many were applied. Hidden settings
    /// (the Google grant) are not: they are read from the file where they are needed, so no child process inherits them.
    /// </summary>
    public static int ApplyToEnvironment(string dataDirectory)
    {
        var applied = 0;
        foreach (var (name, value) in Load(dataDirectory).Where(p => !Catalog.Any(s => s.Name == p.Key && s.Hidden)))
        {
            Environment.SetEnvironmentVariable(name, value);
            applied++;
        }

        return applied;
    }
}
