using System.Security.Cryptography;
using System.Text;

namespace Omi.Infrastructure.Apps;

/// <summary>An application as a discovery source reports it, before filtering and classification.</summary>
public sealed record RawApp(string Name, string LaunchTarget, string Source, string? Publisher, IReadOnlyList<string> ExecutableHints, bool RequiresElevation);

/// <summary>
/// A trusted catalog record. <see cref="LaunchTarget"/> comes only from discovery and is never shown to or accepted from the model:
/// the model only ever holds the display name and the opaque <see cref="Id"/>.
/// </summary>
public sealed record AppEntry(
    string Id, string DisplayName, string LaunchTarget, string Source, string? Publisher, IReadOnlyList<string> ProcessHints, bool Restricted);

public abstract record AppResolution
{
    private AppResolution()
    {
    }

    public sealed record Unique(AppEntry App) : AppResolution;

    /// <summary>Several plausible matches: nothing is guessed, the owner chooses.</summary>
    public sealed record Ambiguous(IReadOnlyList<AppEntry> Candidates) : AppResolution;

    public sealed record NotFound : AppResolution;

    /// <summary>A shell, system-management or elevated tool. It is never launched by OMI in this version.</summary>
    public sealed record Restricted(AppEntry App) : AppResolution;
}

public interface IApplicationSource
{
    IReadOnlyList<RawApp> Discover();
}

public interface IApplicationCatalog
{
    AppResolution Resolve(string? query);

    AppEntry? ById(string? id);

    /// <summary>Launchable (non-restricted) applications matching the query, best matches first.</summary>
    IReadOnlyList<AppEntry> Search(string? query, int max);

    int Count { get; }

    void Refresh();
}

/// <summary>
/// The installed-application catalog: discovered from the sources, de-noised, classified and cached in memory. It is rebuildable at any
/// time (refreshed at startup and once on an explicit miss) and holds no authority of its own: every launch re-resolves the entry here.
/// Matching is deterministic: exact normalized name or alias, then prefix, then contains; if one tier holds several apps nothing is
/// guessed and the candidates are returned.
/// </summary>
public sealed class ApplicationCatalog : IApplicationCatalog
{
    public const int MaxCandidates = 5;

    private static readonly TimeSpan MissRefreshInterval = TimeSpan.FromSeconds(30);

    // Common spoken names mapped to the normalized display name they mean. Small and explicit, not a fuzzy search.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["vscode"] = "visualstudiocode",
        ["code"] = "visualstudiocode",
        ["chrome"] = "googlechrome",
        ["edge"] = "microsoftedge",
        ["المفكرة"] = "notepad",
        ["الحاسبة"] = "calculator",
        ["كروم"] = "googlechrome",
        ["ديسكورد"] = "discord",
        ["سبوتيفاي"] = "spotify",
        ["مستكشفالملفات"] = "fileexplorer",
    };

    private readonly IReadOnlyList<IApplicationSource> _sources;
    private readonly object _gate = new();
    private readonly object _scanGate = new();
    private IReadOnlyList<AppEntry>? _entries;
    private DateTimeOffset _loadedAt;
    private long _scans;
    private int _warmedUp;

    public ApplicationCatalog(IEnumerable<IApplicationSource> sources)
    {
        _sources = [.. sources];
    }

    /// <summary>The real machine catalog, shared by the process. Discovery runs on first use or at startup warm-up.</summary>
    public static ApplicationCatalog Default { get; } = OperatingSystem.IsWindows() ? new([new WindowsApplicationSource(), new WellKnownWindowsAppsSource()]) : new([]);

    public int Count => Entries().Count(e => !e.Restricted);

    /// <summary>
    /// Scans the machine again. Scans never overlap: a full scan is slow COM work on the calling thread, so a caller that arrives while
    /// one runs waits for it and takes its result instead of starting another.
    /// </summary>
    public void Refresh()
    {
        var seen = Interlocked.Read(ref _scans);
        lock (_scanGate)
        {
            if (Interlocked.Read(ref _scans) != seen)
            {
                return;
            }

            var built = Build(_sources);
            lock (_gate)
            {
                _entries = built;
                _loadedAt = DateTimeOffset.UtcNow;
            }

            Interlocked.Increment(ref _scans);
        }
    }

    /// <summary>Starts the first scan in the background, once per catalog: every runtime start asks, only the first one scans.</summary>
    public void WarmUp()
    {
        if (Interlocked.Exchange(ref _warmedUp, 1) == 0)
        {
            _ = Task.Run(Refresh);
        }
    }

    public AppEntry? ById(string? id) =>
        id is null ? null : Entries().FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));

    public AppResolution Resolve(string? query)
    {
        var result = ResolveIn(Entries(), query);
        if (result is AppResolution.NotFound && ShouldRefreshOnMiss())
        {
            Refresh();
            result = ResolveIn(Entries(), query);
        }

        return result;
    }

    public IReadOnlyList<AppEntry> Search(string? query, int max)
    {
        var entries = Entries().Where(e => !e.Restricted).ToList();
        if (string.IsNullOrWhiteSpace(query))
        {
            return [.. entries.OrderBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase).Take(max)];
        }

        if (LooksLikePathOrCommand(query))
        {
            return [];
        }

        var q = Normalize(query);
        if (q.Length == 0)
        {
            return [];
        }

        if (Aliases.TryGetValue(q, out var canonical))
        {
            q = canonical;
        }

        return [.. entries
            .Select(e => (Entry: e, Tier: Tier(Normalize(e.DisplayName), q)))
            .Where(x => x.Tier > 0)
            .OrderBy(x => x.Tier)
            .ThenBy(x => x.Entry.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Entry)
            .Take(max)];
    }

    /// <summary>
    /// The model supplies a name, never a path, a command or arguments. Anything that looks like one cannot be a name and resolves to
    /// nothing, so it can never be mistaken for a request to launch something with extra input.
    /// </summary>
    public static bool LooksLikePathOrCommand(string? query) =>
        query is not null
        && (query.IndexOfAny(['\\', '/', ':', '&', ';', '|', '<', '>', '"', '`', '$', '%', '=', '*', '?', '\r', '\n']) >= 0
            || query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(token => token.StartsWith('-') && token.Length > 1));

    public static AppResolution ResolveIn(IReadOnlyList<AppEntry> entries, string? query)
    {
        if (LooksLikePathOrCommand(query))
        {
            return new AppResolution.NotFound();
        }

        var q = Normalize(query ?? string.Empty);
        if (q.Length == 0)
        {
            return new AppResolution.NotFound();
        }

        if (Aliases.TryGetValue(q, out var canonical))
        {
            q = canonical;
        }

        var scored = entries.Select(e => (Entry: e, Tier: Tier(Normalize(e.DisplayName), q))).Where(x => x.Tier > 0).ToList();
        if (scored.Count == 0)
        {
            return new AppResolution.NotFound();
        }

        var best = scored.Min(x => x.Tier);
        var matches = scored.Where(x => x.Tier == best).Select(x => x.Entry).ToList();
        var launchable = matches.Where(e => !e.Restricted).ToList();
        if (launchable.Count == 0)
        {
            return new AppResolution.Restricted(matches[0]);
        }

        return launchable.Count == 1
            ? new AppResolution.Unique(launchable[0])
            : new AppResolution.Ambiguous([.. launchable.OrderBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase).Take(MaxCandidates)]);
    }

    /// <summary>1 exact, 2 prefix, 3 contains, 4 the query contains the whole name; 0 no match.</summary>
    private static int Tier(string name, string q)
    {
        if (name == q)
        {
            return 1;
        }

        if (q.Length >= 2 && name.StartsWith(q, StringComparison.Ordinal))
        {
            return 2;
        }

        if (q.Length >= 3 && name.Contains(q, StringComparison.Ordinal))
        {
            return 3;
        }

        return name.Length >= 4 && q.Contains(name, StringComparison.Ordinal) ? 4 : 0;
    }

    public static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    public static string IdFor(string launchTarget) =>
        "app-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(launchTarget.ToLowerInvariant())))[..12].ToLowerInvariant();

    internal static IReadOnlyList<AppEntry> Build(IEnumerable<IApplicationSource> sources)
    {
        var byName = new Dictionary<string, AppEntry>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            IReadOnlyList<RawApp> found;
            try
            {
                found = source.Discover();
            }
            catch (Exception)
            {
                // One failing source never empties the catalog.
                continue;
            }

            foreach (var raw in found)
            {
                if (string.IsNullOrWhiteSpace(raw.Name) || string.IsNullOrWhiteSpace(raw.LaunchTarget) || ApplicationNoise.IsNoise(raw.Name))
                {
                    continue;
                }

                var key = Normalize(raw.Name);
                if (key.Length == 0)
                {
                    continue;
                }

                var hints = ApplicationNoise.CleanHints(raw.ExecutableHints);
                var restricted = raw.RequiresElevation || RestrictedApplications.IsRestricted(raw.Name, raw.ExecutableHints.Select(h => Path.GetFileNameWithoutExtension(h)));
                var entry = new AppEntry(IdFor(raw.LaunchTarget), raw.Name.Trim(), raw.LaunchTarget, raw.Source, raw.Publisher, hints, restricted);
                if (byName.TryGetValue(key, out var existing))
                {
                    // The same name from two places is one application; it is restricted if any copy is.
                    byName[key] = existing with
                    {
                        Restricted = existing.Restricted || restricted,
                        ProcessHints = [.. existing.ProcessHints.Union(hints, StringComparer.OrdinalIgnoreCase)],
                    };
                }
                else
                {
                    byName[key] = entry;
                }
            }
        }

        return [.. byName.Values.OrderBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)];
    }

    private IReadOnlyList<AppEntry> Entries()
    {
        lock (_gate)
        {
            if (_entries is not null)
            {
                return _entries;
            }
        }

        Refresh();
        lock (_gate)
        {
            return _entries!;
        }
    }

    private bool ShouldRefreshOnMiss()
    {
        lock (_gate)
        {
            return DateTimeOffset.UtcNow - _loadedAt > MissRefreshInterval;
        }
    }
}

/// <summary>Drops shortcuts that are not applications: uninstallers, helpers, documents, links.</summary>
public static class ApplicationNoise
{
    private static readonly string[] NameFragments =
    [
        "uninstall", "readme", "release notes", "documentation", "user manual", "user guide", "license", "changelog", "website",
        "على الإنترنت", "إلغاء التثبيت", "help", "support", "setup", "installer", "updater", "repair", "report a", "feedback", "reset preferences", "cache files",
    ];

    private static readonly HashSet<string> HelperExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "update", "updater", "setup", "install", "installer", "uninstall", "uninst", "unins000", "launcher", "squirrel", "msiexec",
        "rundll32", "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "dotnet", "java", "javaw", "node", "python", "pythonw",
        // Words too generic to identify one application's process.
        "microsoft", "windows", "application", "program", "main", "client", "desktop", "service", "host", "helper", "agent",
    };

    public static bool IsNoise(string name)
    {
        var lower = name.ToLowerInvariant();
        return NameFragments.Any(lower.Contains);
    }

    public static IReadOnlyList<string> CleanHints(IEnumerable<string> hints) =>
        [.. hints
            .Select(h => h.Trim())
            .Where(h => h.Length >= 3 && h.Length <= 64 && !HelperExecutables.Contains(h) && h.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' or ' ' or '+'))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
}

/// <summary>
/// The classes of application OMI never launches itself: shells and terminals, script interpreters and developer shells, registry,
/// scheduling, policy, services, computer and disk management, and credential or security administration tools. A small explicit list:
/// refusing them keeps "open an app" from becoming "run a command".
/// </summary>
public static class RestrictedApplications
{
    private static readonly string[] NamePhrases =
    [
        "powershell", "command prompt", "windows terminal", "developer command", "x64 native tools", "x86 native tools", "native tools command",
        "registry editor", "task scheduler", "local security policy", "group policy", "computer management", "disk management",
        "create and format", "defragment", "credential", "windows security", "administrative tools", "windows tools", "system configuration",
        "system information", "event viewer", "component services", "odbc data sources", "iscsi", "wsl", "ubuntu", "debian", "git bash",
        "git cmd", "msys", "mingw", "anaconda prompt", "python", "terminal", "task manager", "resource monitor", "performance monitor",
        "print management", "memory diagnostic", "remote desktop",
    ];

    private static readonly HashSet<string> ExactNames = new(StringComparer.Ordinal)
    {
        "services", "cmd", "bash", "shell", "console", "run", "regedit", "mmc",
    };

    private static readonly HashSet<string> Executables = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "powershell_ise", "cmd", "wt", "windowsterminal", "regedit", "taskschd", "secpol", "gpedit", "services", "compmgmt",
        "diskmgmt", "mmc", "wsl", "bash", "sh", "python", "pythonw", "cscript", "wscript", "mshta", "conhost", "taskmgr", "eventvwr", "msconfig",
        "cmstp", "rundll32", "control", "mstsc", "lusrmgr", "dfrgui", "perfmon", "resmon", "mdsched", "odbcad32", "iscsicpl", "comexp",
    };

    public static bool IsRestricted(string displayName, IEnumerable<string> executableHints)
    {
        var lower = displayName.ToLowerInvariant();
        var compact = ApplicationCatalog.Normalize(displayName);
        return ExactNames.Contains(compact)
               || NamePhrases.Any(p => lower.Contains(p))
               || executableHints.Any(Executables.Contains);
    }
}
