namespace Jarvis.Infrastructure.Computer;

public abstract record PathResolution
{
    private PathResolution()
    {
    }

    public sealed record Found(string Path) : PathResolution;

    /// <summary>Nothing matches. <see cref="Message"/> is a plain sentence for the owner.</summary>
    public sealed record NotFound(string Message) : PathResolution;

    /// <summary>Several places match: nothing is guessed, the owner chooses.</summary>
    public sealed record Ambiguous(IReadOnlyList<string> Candidates, string Message) : PathResolution;

    /// <summary>Policy or form refused it.</summary>
    public sealed record Refused(string Message) : PathResolution;
}

/// <summary>
/// Turns what the owner said into one concrete canonical path: an opaque handle from an earlier listing, a natural folder name
/// (Desktop, سطح المكتب, Downloads, التنزيلات...), a drive path, or a bare name that exists directly in one owner folder. Several matches
/// are never guessed between. The result has always passed the path policy for the stated use.
/// </summary>
public sealed class PathResolver(ComputerEnvironment environment, PathPolicy policy, FileHandles handles)
{
    private static readonly Dictionary<string, string> Aliases = BuildAliases();

    public PathResolution Resolve(string? raw, PathUse use, bool mustExist)
    {
        var text = raw?.Trim().Trim('"') ?? string.Empty;
        if (text.Length == 0)
        {
            return new PathResolution.Refused("لم يُحدد مسار.");
        }

        string candidate;
        if (FileHandles.IsHandle(text))
        {
            if (!handles.TryGet(text, out var known))
            {
                return new PathResolution.NotFound("ما عدتش أتذكر هذا العنصر. دوّر عليه من جديد.");
            }

            candidate = known;
        }
        else
        {
            var built = Build(text.Replace('/', '\\'), mustExist);
            if (built is PathResolution.Found found)
            {
                candidate = found.Path;
            }
            else
            {
                return built;
            }
        }

        var normalized = PathPolicy.Normalize(candidate, out var error);
        if (normalized is null)
        {
            return new PathResolution.Refused(error);
        }

        var verdict = policy.Evaluate(normalized, use);
        if (verdict != PathVerdict.Allowed)
        {
            return new PathResolution.Refused(PathPolicy.Reason(verdict));
        }

        if (mustExist && !File.Exists(normalized) && !Directory.Exists(normalized))
        {
            return new PathResolution.NotFound("ما لقيت هذا الملف أو المجلد.");
        }

        return new PathResolution.Found(normalized);
    }

    /// <summary>The folder for a natural name (desktop, downloads...), or null.</summary>
    public string? KnownFolder(string name)
    {
        var key = Fold(name);
        if (!Aliases.TryGetValue(key, out var folder))
        {
            return null;
        }

        return folder == "home" ? environment.UserProfile : environment.Folders.GetValueOrDefault(folder);
    }

    private PathResolution Build(string text, bool mustExist)
    {
        var drive = text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':';
        if (drive)
        {
            return text.Length >= 3 && text[2] == '\\' || text.Length == 2
                ? new PathResolution.Found(text.Length == 2 ? text + "\\" : text)
                : new PathResolution.Refused("اكتب المسار كاملاً مع الشرطة المائلة، مثل C:\\Users.");
        }

        if (text.StartsWith('\\'))
        {
            return new PathResolution.Refused("اكتب مساراً كاملاً مع حرف القرص، أو اسم المجلد (Desktop, Downloads...).");
        }

        var segments = text.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s == ".."))
        {
            return new PathResolution.Refused("المسار غير صالح.");
        }

        var rest = segments.Skip(1).ToArray();
        var first = segments[0];
        if (KnownFolder(first) is { } known)
        {
            return new PathResolution.Found(rest.Length == 0 ? known : Path.Combine([known, .. rest]));
        }

        // A natural folder name that has no trustworthy folder on this machine is unresolved: never a same-named folder found elsewhere.
        if (Aliases.ContainsKey(Fold(first)))
        {
            return new PathResolution.NotFound($"ما قدرت أحدد مجلد \"{first}\" على هذا الجهاز. اكتب مساره الكامل.");
        }

        // A bare name: it must be an item that exists directly in exactly one of the owner's folders.
        var matches = new List<string>();
        foreach (var root in environment.OwnerRoots.Concat([environment.InboxDirectory, environment.ScreenshotDirectory]).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            var exact = Path.Combine(root, first);
            if (File.Exists(exact) || Directory.Exists(exact))
            {
                matches.Add(exact);
            }
        }

        if (matches.Count == 0 && first.IndexOf('.') < 0)
        {
            // "report" for report.pdf: only when exactly one item in all the owner's folders has that name without its extension.
            foreach (var root in environment.OwnerRoots.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
            {
                try
                {
                    matches.AddRange(Directory.EnumerateFileSystemEntries(root)
                        .Where(e => string.Equals(Path.GetFileNameWithoutExtension(e), first, StringComparison.OrdinalIgnoreCase)));
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    // An unreadable folder simply has no match.
                }
            }
        }

        matches = [.. matches.Distinct(StringComparer.OrdinalIgnoreCase)];
        switch (matches.Count)
        {
            case 0:
                return mustExist
                    ? new PathResolution.NotFound($"ما لقيت \"{first}\" في المجلدات الرئيسية. اكتب مكانه أو دوّر عليه.")
                    : new PathResolution.Refused("حدد المكان: مثلاً Desktop أو Downloads أو Documents.");
            case 1:
                return new PathResolution.Found(rest.Length == 0 ? matches[0] : Path.Combine([matches[0], .. rest]));
            default:
                return new PathResolution.Ambiguous(matches, $"لقيت أكثر من \"{first}\". أي واحد تقصد؟");
        }
    }

    private static string Fold(string text)
    {
        var chars = text.Trim().ToLowerInvariant().Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا').Replace('ة', 'ه').Replace('ى', 'ي').Replace('_', ' ');
        return chars;
    }

    private static Dictionary<string, string> BuildAliases()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string folder, params string[] names)
        {
            foreach (var name in names)
            {
                map[Fold(name)] = folder;
            }
        }

        Add("desktop", "desktop", "سطح المكتب", "الديسكتوب", "ديسكتوب", "الدسكتوب", "دسكتوب", "المكتب");
        Add("downloads", "downloads", "download", "التنزيلات", "تنزيلات", "التحميلات", "تحميلات", "الداونلودز", "داونلودز", "الداونلود", "داونلود");
        Add("documents", "documents", "document", "docs", "المستندات", "مستندات", "الوثائق", "وثائق");
        Add("pictures", "pictures", "picture", "photos", "الصور", "صور");
        Add("videos", "videos", "video", "الفيديوهات", "فيديوهات", "الفيديو", "فيديو");
        Add("music", "music", "الموسيقى", "موسيقى", "الاغاني", "الأغاني");
        Add("home", "home", "~", "الرئيسية", "المستخدم");
        return map;
    }
}
