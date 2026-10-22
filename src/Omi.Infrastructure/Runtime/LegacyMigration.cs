using System.Collections;

namespace Omi.Infrastructure.Runtime;

/// <summary>
/// Carries an existing installation over from the product's previous name (JARVIS) to OMI, once and without losing anything: the
/// owner's environment variables keep working, the data directory and its database are moved (not copied), and the three folders
/// the runtime writes into follow. Every step moves or mirrors and never deletes; a move that cannot be done (a file in use) leaves
/// the old location in force, and a new location that already exists always wins. This is the only place that names the old product.
/// </summary>
public static class LegacyMigration
{
    private const string OldPrefix = "JARVIS_";
    private const string NewPrefix = "OMI_";
    private const string OldDirectory = "JARVIS";
    private const string OldDatabase = "jarvis.db";
    private const string NewDatabase = "omi.db";

    /// <summary>
    /// Makes every <c>JARVIS_*</c> setting the owner already has available as <c>OMI_*</c> (an <c>OMI_*</c> that is already set wins),
    /// so the keys, tokens and model choices set under the old name keep working. Call it first thing in each process.
    /// </summary>
    public static void ApplyEnvironment()
    {
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && key.StartsWith(OldPrefix, StringComparison.Ordinal) && entry.Value is string value && value.Length > 0)
            {
                var next = NewPrefix + key[OldPrefix.Length..];
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(next)))
                {
                    Environment.SetEnvironmentVariable(next, value);
                }
            }
        }
    }

    /// <summary>
    /// The data directory to use: the configured one if the owner set <c>OMI_DATA_DIR</c>, otherwise <c>%LOCALAPPDATA%\OMI</c> after the
    /// old <c>%LOCALAPPDATA%\JARVIS</c> has been moved there. If the move is impossible right now the old directory is returned, so
    /// nothing the owner has is ever hidden.
    /// </summary>
    public static string ResolveDataDirectory(Func<string, string?> environment) =>
        Resolve(environment, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary><see cref="ResolveDataDirectory"/> for a given local application data folder (so it can be tried on a temporary one).</summary>
    public static string Resolve(Func<string, string?> environment, string localAppData)
    {
        if (environment("OMI_DATA_DIR") is { Length: > 0 } configured)
        {
            return configured;
        }

        var directory = Path.Combine(localAppData, "OMI");
        var legacy = Path.Combine(localAppData, OldDirectory);
        if (!Directory.Exists(legacy) || string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase))
        {
            return directory;
        }

        try
        {
            if (Directory.Exists(directory))
            {
                if (Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    // OMI already has data of its own: it wins, and the old directory is left alone.
                    return directory;
                }

                // An empty directory (a client created it before the move) must not block the move.
                Directory.Delete(directory);
            }

            Directory.Move(legacy, directory);
            return directory;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return legacy;
        }
    }

    /// <summary>Renames the database (and its journal files) of the old name inside <paramref name="dataDirectory"/>, if the new one does not exist.</summary>
    public static void RenameDatabase(string dataDirectory)
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
        {
            var old = Path.Combine(dataDirectory, OldDatabase + suffix);
            var next = Path.Combine(dataDirectory, NewDatabase + suffix);
            try
            {
                if (File.Exists(old) && !File.Exists(next) && (suffix.Length > 0 || !File.Exists(Path.Combine(dataDirectory, NewDatabase))))
                {
                    File.Move(old, next);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // In use: the next start tries again.
            }
        }
    }

    /// <summary>Renames a folder the runtime writes into (screenshots, inbox, downloads) from the old product name, when only the old one exists.</summary>
    public static void MoveFolder(string parent, string oldName, string newName)
    {
        try
        {
            var old = Path.Combine(parent, oldName);
            var next = Path.Combine(parent, newName);
            if (Directory.Exists(old) && !Directory.Exists(next))
            {
                Directory.Move(old, next);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // The old folder stays where it is.
        }
    }

    /// <summary>The three user folders: <c>JARVIS Screenshots</c>, <c>JARVIS Inbox</c> and <c>JARVIS Downloads</c> become <c>OMI …</c>.</summary>
    public static void MoveUserFolders()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (pictures.Length > 0)
        {
            MoveFolder(pictures, "JARVIS Screenshots", "OMI Screenshots");
        }

        MoveFolder(downloads, "JARVIS Inbox", "OMI Inbox");
        MoveFolder(downloads, "JARVIS Downloads", "OMI Downloads");
    }
}
