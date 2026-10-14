using System.Text.Json;

namespace Jarvis.Shell;

/// <summary>The few shell preferences. No secrets, no conversation, no second database: just how the window should behave.</summary>
public sealed record ShellSettings
{
    /// <summary>Open the Desktop window at login (separate from starting the runtime).</summary>
    public bool StartAtLogin { get; init; }

    /// <summary>Start the JARVIS runtime at login, without any window.</summary>
    public bool StartRuntimeAtLogin { get; init; }

    public bool MinimizeToTray { get; init; } = true;

    /// <summary>"auto", "ar" or "en".</summary>
    public string Language { get; init; } = "auto";

    public bool ReducedMotion { get; init; }

    public bool ShowTelegramStatus { get; init; } = true;

    public double? Left { get; init; }

    public double? Top { get; init; }

    public double? Width { get; init; }

    public double? Height { get; init; }

    public bool Maximized { get; init; }
}

public sealed class ShellSettingsStore(string path)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public ShellSettings Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<ShellSettings>(File.ReadAllText(path)) ?? new ShellSettings() : new ShellSettings();
        }
        catch (Exception failure) when (failure is IOException or JsonException or UnauthorizedAccessException)
        {
            return new ShellSettings();
        }
    }

    public void Save(ShellSettings settings)
    {
        try
        {
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // Preferences are a convenience: a failed save is not worth interrupting anything.
        }
    }
}
