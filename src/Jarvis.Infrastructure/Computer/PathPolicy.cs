namespace Jarvis.Infrastructure.Computer;

/// <summary>What a path is being used for. Listing names is the most permissive; reading content or sending is stricter; changing is strictest.</summary>
public enum PathUse
{
    /// <summary>Only names, sizes and dates are looked at.</summary>
    List,

    /// <summary>The content of the item is read, copied, archived or sent.</summary>
    Read,

    /// <summary>Something new is created inside (a copy, a new folder, an extraction). An owner folder may receive items; its own place is protected.</summary>
    Write,

    /// <summary>The item is created, changed, moved, renamed or deleted.</summary>
    Mutate,
}

public enum PathVerdict
{
    Allowed,

    /// <summary>Not a plain local Windows path (network, device, stream, reserved name, bad characters).</summary>
    Invalid,

    /// <summary>JARVIS's own data.</summary>
    Private,

    /// <summary>Another user's profile.</summary>
    OtherUser,

    /// <summary>The system, programs, application data, drive roots and the owner folders themselves.</summary>
    Protected,

    /// <summary>Credential, key or browser-secret material.</summary>
    Sensitive,
}

/// <summary>
/// The single place that decides whether a path may be used for a purpose. It fails closed: system and program folders, application
/// data, other users' profiles, JARVIS's own data, SSH/cloud/browser credential stores and key files are never read or changed, and
/// executables are recognised so they are never run. It looks only at the path text (and whether an entry is a link), never at content.
/// </summary>
public sealed class PathPolicy(ComputerEnvironment environment)
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // Directories that hold keys, tokens or sessions wherever they appear.
    private static readonly HashSet<string> SensitiveDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".gcloud", ".docker", "$recycle.bin", "system volume information",
    };

    // Contiguous folder-name sequences of browser profiles and Windows credential stores.
    private static readonly string[][] SensitiveSequences =
    [
        ["google", "chrome", "user data"],
        ["microsoft", "edge", "user data"],
        ["bravesoftware", "brave-browser", "user data"],
        ["vivaldi", "user data"],
        ["opera software"],
        ["mozilla", "firefox", "profiles"],
        ["microsoft", "credentials"],
        ["microsoft", "protect"],
        ["microsoft", "vault"],
        ["microsoft", "crypto"],
    ];

    private static readonly HashSet<string> SensitiveFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "authorized_keys", ".netrc", ".git-credentials", ".npmrc", ".pypirc", ".env",
        "login data", "cookies", "web data", "key3.db", "key4.db", "logins.json", "signons.sqlite", "ntuser.dat", "sam", "security",
        "ntds.dit", "wallet.dat", "credentials", "credentials.json", "secrets.json", "token.json",
    };

    private static readonly HashSet<string> SensitiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".key", ".pfx", ".p12", ".ppk", ".kdbx", ".kdb", ".keystore", ".jks", ".ovpn", ".rdp", ".gpg", ".wallet",
    };

    private static readonly string[] SensitiveWords = ["password", "passwd", "credential", "secret", "private key", "seed phrase", "recovery key"];

    // Types that run or install when opened. They can be listed, copied, moved, renamed and archived, but never opened or executed.
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msp", ".msu", ".bat", ".cmd", ".com", ".scr", ".pif", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".hta", ".cpl", ".msc", ".reg", ".lnk", ".url", ".jar", ".py", ".pyw", ".appx", ".msix", ".appxbundle",
        ".msixbundle", ".application", ".gadget", ".inf", ".sh", ".dll", ".sys", ".ocx", ".diagcab",
    };

    public ComputerEnvironment Environment { get; } = environment;

    public static string Key(string path) => path.TrimEnd('\\', '/').ToUpperInvariant();

    public static bool IsUnder(string path, string root)
    {
        var p = path.TrimEnd('\\', '/');
        var r = root.TrimEnd('\\', '/');
        if (r.Length == 0)
        {
            return false;
        }

        return p.Equals(r, StringComparison.OrdinalIgnoreCase)
               || (p.Length > r.Length && p.StartsWith(r, StringComparison.OrdinalIgnoreCase) && (p[r.Length] == '\\' || r.EndsWith(':')));
    }

    public static bool Overlaps(string a, string b) => IsUnder(a, b) || IsUnder(b, a);

    /// <summary>The full path of a plain local Windows path, or null with a plain reason.</summary>
    public static string? Normalize(string? raw, out string error)
    {
        error = string.Empty;
        var text = raw?.Trim().Trim('"');
        if (string.IsNullOrEmpty(text))
        {
            error = "المسار فارغ.";
            return null;
        }

        if (text.StartsWith("\\\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal))
        {
            error = "المسارات الشبكية وأجهزة النظام غير مدعومة.";
            return null;
        }

        if (text.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 || text.Any(char.IsControl) || text.IndexOf(':', Math.Min(2, text.Length)) >= 0)
        {
            error = "المسار يحتوي على رموز غير صالحة.";
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(text);
        }
        catch (Exception failure) when (failure is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            error = "المسار غير صالح.";
            return null;
        }

        foreach (var piece in text.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            // Windows silently drops a trailing dot or space, which would make two names the same item.
            if (piece is not ("." or "..") && (piece.EndsWith('.') || piece.EndsWith(' ')))
            {
                error = "اسم غير صالح في Windows.";
                return null;
            }
        }

        var root = Path.GetPathRoot(full) ?? string.Empty;
        var rest = full[root.Length..];
        foreach (var segment in rest.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var stem = segment.Split('.')[0];
            if (ReservedNames.Contains(stem) || segment.EndsWith(' ') || segment.EndsWith('.'))
            {
                error = "اسم غير صالح في Windows.";
                return null;
            }
        }

        return rest.Length == 0 ? root : full.TrimEnd('\\');
    }

    public PathVerdict Evaluate(string fullPath, PathUse use)
    {
        if (fullPath.Length < 2 || fullPath.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return PathVerdict.Invalid;
        }

        var inbox = Environment.InboxDirectory;
        var screenshots = Environment.ScreenshotDirectory;
        if (IsUnder(fullPath, Environment.PrivateDirectory) && !IsUnder(fullPath, inbox) && !IsUnder(fullPath, screenshots))
        {
            return PathVerdict.Private;
        }

        if (IsUnder(fullPath, Environment.UsersRoot) && !IsUnder(fullPath, Environment.UserProfile)
            && !IsUnder(fullPath, Path.Combine(Environment.UsersRoot, "Public")))
        {
            return PathVerdict.OtherUser;
        }

        var segments = fullPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => SensitiveDirectories.Contains(s)) || ContainsSequence(segments))
        {
            return PathVerdict.Sensitive;
        }

        if (use == PathUse.Read && IsSensitiveFile(fullPath))
        {
            return PathVerdict.Sensitive;
        }

        if (use is PathUse.List or PathUse.Read)
        {
            return PathVerdict.Allowed;
        }

        if (Environment.ProtectedRoots.Any(r => IsUnder(fullPath, r)) || (use == PathUse.Mutate && IsOwnerContainer(fullPath)))
        {
            return PathVerdict.Protected;
        }

        if (Environment.NoMutationRoots.Any(r => IsUnder(fullPath, r)) && !IsUnder(fullPath, Environment.TempDirectory))
        {
            return PathVerdict.Protected;
        }

        var systemDrive = Path.GetPathRoot(Environment.SystemDriveRoot) ?? Environment.SystemDriveRoot;
        if (IsUnder(fullPath, systemDrive) && !IsUnder(fullPath, Environment.UserProfile) && !IsUnder(fullPath, Environment.TempDirectory))
        {
            return PathVerdict.Protected;
        }

        return PathVerdict.Allowed;
    }

    /// <summary>True for the owner folders themselves, the profile, the users folder, the temp folder and drive roots: they are never moved, renamed or deleted.</summary>
    public bool IsOwnerContainer(string fullPath)
    {
        var key = Key(fullPath);
        return Environment.Folders.Values.Any(v => Key(v) == key)
               || Key(Environment.UserProfile) == key
               || Key(Environment.UsersRoot) == key
               || Key(Environment.TempDirectory) == key
               || Key(Environment.PrivateDirectory) == key
               || Environment.NoMutationRoots.Any(v => Key(v) == key)
               || (Path.GetPathRoot(fullPath) is { } root && Key(root) == key);
    }

    public static bool IsSensitiveFile(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        if (name.Length == 0)
        {
            return false;
        }

        if (SensitiveFileNames.Contains(name) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
            || SensitiveExtensions.Contains(Path.GetExtension(name)))
        {
            return true;
        }

        var lower = name.ToLowerInvariant();
        return SensitiveWords.Any(lower.Contains);
    }

    public static bool IsExecutable(string path) => ExecutableExtensions.Contains(Path.GetExtension(path.TrimEnd('\\')));

    /// <summary>Whether this entry is a symbolic link or junction (not a cloud placeholder). Such entries are never followed.</summary>
    public static bool IsLink(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.Exists && info.LinkTarget is not null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Whether any folder above the item (below its owner root) is a link: acting through it could leave the intended location.</summary>
    public bool HasLinkAncestor(string fullPath)
    {
        var floor = Environment.OwnerRoots.Concat(Environment.DriveRoots())
            .Where(r => IsUnder(fullPath, r) && Key(r) != Key(fullPath))
            .OrderByDescending(r => r.Length)
            .FirstOrDefault();
        var current = Path.GetDirectoryName(fullPath);
        while (current is not null && (floor is null || (IsUnder(current, floor) && Key(current) != Key(floor))))
        {
            if (IsLink(current))
            {
                return true;
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    public static string Reason(PathVerdict verdict) => verdict switch
    {
        PathVerdict.Invalid => "هذا ليس مساراً محلياً صالحاً.",
        PathVerdict.Private => "هذا المكان خاص بـJARVIS ولا أتعامل معه.",
        PathVerdict.OtherUser => "هذا ملف مستخدم آخر ولا أتعامل معه.",
        PathVerdict.Protected => "هذا مكان محمي (نظام Windows أو البرامج أو بيانات التطبيقات) ولا أغيّره.",
        PathVerdict.Sensitive => "هذا يبدو ملفاً حساساً (مفاتيح أو كلمات مرور أو بيانات متصفح) ولا أقرأه أو أرسله.",
        _ => string.Empty,
    };

    private static bool ContainsSequence(string[] segments)
    {
        foreach (var sequence in SensitiveSequences)
        {
            for (var i = 0; i + sequence.Length <= segments.Length; i++)
            {
                var match = true;
                for (var j = 0; j < sequence.Length && match; j++)
                {
                    match = segments[i + j].Equals(sequence[j], StringComparison.OrdinalIgnoreCase);
                }

                if (match)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
