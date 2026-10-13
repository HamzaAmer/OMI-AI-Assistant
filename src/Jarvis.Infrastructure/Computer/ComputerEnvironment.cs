using System.Runtime.InteropServices;

namespace Jarvis.Infrastructure.Computer;

/// <summary>
/// The owner's data locations and the places JARVIS must never change or read. Real Windows folders in production, a sandbox in tests.
/// Everything the filesystem tools do is resolved against this one object, so there is one place that says what is "the owner's data".
/// </summary>
public sealed class ComputerEnvironment
{
    /// <summary>Known owner folders by key: desktop, downloads, documents, pictures, videos, music.</summary>
    public required IReadOnlyDictionary<string, string> Folders { get; init; }

    /// <summary>The owner's profile folder (home).</summary>
    public required string UserProfile { get; init; }

    /// <summary>The folder that holds all user profiles (C:\Users). Other profiles under it are off limits.</summary>
    public required string UsersRoot { get; init; }

    /// <summary>The Windows directory, Program Files, ProgramData and similar: never changed, listed only.</summary>
    public required IReadOnlyList<string> ProtectedRoots { get; init; }

    /// <summary>Application data folders: listed, never changed (except the temp folder below).</summary>
    public required IReadOnlyList<string> NoMutationRoots { get; init; }

    /// <summary>JARVIS's own data (database, audit trail): neither read nor changed through the filesystem tools.</summary>
    public required string PrivateDirectory { get; init; }

    /// <summary>The user temp folder: the one place inside application data where changes are allowed.</summary>
    public required string TempDirectory { get; init; }

    /// <summary>The root of the system drive, for example C:\. Outside the owner's profile it is protected.</summary>
    public required string SystemDriveRoot { get; init; }

    /// <summary>Where JARVIS keeps screenshots it was asked for.</summary>
    public required string ScreenshotDirectory { get; init; }

    /// <summary>Where files the owner sends over Telegram are stored.</summary>
    public required string InboxDirectory { get; init; }

    /// <summary>The roots of the fixed and removable drives, read live.</summary>
    public Func<IReadOnlyList<string>> DriveRoots { get; init; } = DefaultDriveRoots;

    /// <summary>The folders the owner's natural names refer to, in the order bare names are looked up.</summary>
    public IEnumerable<string> OwnerRoots => Folders.Values.Concat([UserProfile]).Distinct(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<string> DefaultDriveRoots() =>
        [.. DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable).Select(d => d.RootDirectory.FullName)];

    public static ComputerEnvironment ForWindows(string dataDirectory)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var usersRoot = Path.GetDirectoryName(profile) ?? profile;
        string[] protectedFolders =
        [
            windows,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        ];

        // A known folder that Windows points at a drive root (or another system place) is not "that folder": scoping a query to it would
        // scan the whole drive. It falls back to the standard profile folder when that exists, otherwise it is simply unresolved.
        string? Usable(string? configured, string standardName) =>
            UsableFolder(configured, profile, usersRoot, protectedFolders, standardName);

        var downloads = Usable(KnownFolder(new Guid("374DE290-123F-4565-9164-39C4925E467B")), "Downloads");
        var pictures = Usable(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Pictures");
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, string? path)
        {
            if (path is not null)
            {
                found[key] = path;
            }
        }

        Add("desktop", Usable(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Desktop"));
        Add("downloads", downloads);
        Add("documents", Usable(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Documents"));
        Add("pictures", pictures);
        Add("videos", Usable(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Videos"));
        Add("music", Usable(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Music"));
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\');
        var protectedRoots = protectedFolders;
        string[] noMutation =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ];

        return new ComputerEnvironment
        {
            Folders = found,
            UserProfile = profile,
            UsersRoot = usersRoot,
            ProtectedRoots = [.. protectedRoots.Where(r => r.Length > 0)],
            NoMutationRoots = [.. noMutation.Where(r => r.Length > 0)],
            PrivateDirectory = dataDirectory,
            TempDirectory = temp,
            SystemDriveRoot = Path.GetPathRoot(windows) ?? "C:\\",
            ScreenshotDirectory = Path.Combine(pictures ?? Path.Combine(profile, "Pictures"), "JARVIS Screenshots"),
            InboxDirectory = Path.Combine(downloads ?? Path.Combine(profile, "Downloads"), "JARVIS Inbox"),
        };
    }

    /// <summary>
    /// The folder to use for a known folder, or null if it cannot be trusted. A configured path that is empty, a drive root, the profile,
    /// the users folder or a system/program folder is rejected; then the standard folder under the profile is used if it exists.
    /// </summary>
    public static string? UsableFolder(string? configured, string profile, string usersRoot, IEnumerable<string> systemFolders, string standardName)
    {
        static string Trim(string p) => p.TrimEnd('\\', '/');

        bool Bad(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return true;
            }

            var full = Trim(path);
            var root = Path.GetPathRoot(path);
            return (root is not null && Trim(root).Equals(full, StringComparison.OrdinalIgnoreCase))
                   || full.Equals(Trim(profile), StringComparison.OrdinalIgnoreCase)
                   || full.Equals(Trim(usersRoot), StringComparison.OrdinalIgnoreCase)
                   || systemFolders.Any(s => s.Length > 0 && full.StartsWith(Trim(s), StringComparison.OrdinalIgnoreCase));
        }

        if (!Bad(configured))
        {
            return configured;
        }

        var standard = Path.Combine(profile, standardName);
        return Directory.Exists(standard) ? standard : null;
    }

    private static string? KnownFolder(Guid id)
    {
        try
        {
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var pointer) != 0)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(pointer);
            }
            finally
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }
        catch (Exception failure) when (failure is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}
