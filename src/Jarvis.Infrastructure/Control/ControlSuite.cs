using System.Collections.Concurrent;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.Runtime;

namespace Jarvis.Infrastructure.Control;

public enum DownloadState
{
    Active,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>One download JARVIS knows about. The path never leaves this process: the model and the owner see the id and the file name.</summary>
public sealed class DownloadEntry(string id, string fileName, string path, DateTimeOffset started)
{
    public string Id { get; } = id;

    public string FileName { get; set; } = fileName;

    public string Path { get; set; } = path;

    public DateTimeOffset Started { get; } = started;

    public DownloadState State { get; set; } = DownloadState.Active;

    public long Bytes { get; set; }

    public long? Total { get; set; }

    public string? Detail { get; set; }

    /// <summary>Set by the browser backend so a cancel reaches the real transfer.</summary>
    public Func<Task>? Cancel { get; set; }

    public bool IsProgram => DownloadBoard.IsProgramFile(FileName);
}

/// <summary>
/// The unified list of downloads JARVIS started or recognised: what is active (with progress), what finished, what was cancelled.
/// Files land in one JARVIS folder inside the owner's Downloads; a name is always sanitized and never overwrites; a program or script is
/// kept and reported as such but is never started by JARVIS.
/// </summary>
public sealed class DownloadBoard(string directory, TimeProvider? time = null)
{
    private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".scr", ".com", ".pif", ".msp", ".msix", ".appx",
        ".reg", ".lnk", ".hta", ".jar", ".cpl", ".dll", ".sys", ".apk",
    };

    private readonly ConcurrentDictionary<string, DownloadEntry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private int _counter;

    public string Directory { get; } = directory;

    public static bool IsProgramFile(string fileName) => ProgramExtensions.Contains(System.IO.Path.GetExtension(fileName));

    /// <summary>A plain file name: no folders, no reserved characters or device names, no dots or spaces at the end, bounded length.</summary>
    public static string SafeFileName(string? suggested, string fallback = "download")
    {
        var name = System.IO.Path.GetFileName((suggested ?? string.Empty).Replace('/', '\\'));
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var cleaned = new string([.. name.Where(c => !invalid.Contains(c) && !char.IsControl(c))]).Trim().TrimEnd('.', ' ');
        if (cleaned.Length == 0)
        {
            cleaned = fallback;
        }

        var stem = System.IO.Path.GetFileNameWithoutExtension(cleaned);
        string[] reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "LPT1", "LPT2", "LPT3"];
        if (reserved.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            cleaned = "_" + cleaned;
        }

        return cleaned.Length > 120 ? cleaned[..100] + System.IO.Path.GetExtension(cleaned) : cleaned;
    }

    /// <summary>A path inside the JARVIS download folder that does not exist yet (a counter is added; nothing is overwritten).</summary>
    public string UniquePath(string fileName)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
        var extension = System.IO.Path.GetExtension(fileName);
        var candidate = System.IO.Path.Combine(Directory, fileName);
        for (var i = 2; System.IO.File.Exists(candidate) || _entries.Values.Any(e => string.Equals(e.Path, candidate, StringComparison.OrdinalIgnoreCase)); i++)
        {
            candidate = System.IO.Path.Combine(Directory, $"{stem} ({i}){extension}");
        }

        return candidate;
    }

    public DownloadEntry Start(string suggestedName)
    {
        var name = SafeFileName(suggestedName);
        var path = UniquePath(name);
        var id = "dl-" + Interlocked.Increment(ref _counter).ToString("x4", System.Globalization.CultureInfo.InvariantCulture);
        var entry = new DownloadEntry(id, System.IO.Path.GetFileName(path), path, _time.GetUtcNow());
        _entries[id] = entry;
        if (_entries.Count > 200)
        {
            foreach (var old in _entries.Values.Where(e => e.State != DownloadState.Active).OrderBy(e => e.Started).Take(50))
            {
                _entries.TryRemove(old.Id, out _);
            }
        }

        return entry;
    }

    public DownloadEntry? Find(string? id) => id is not null && _entries.TryGetValue(id, out var entry) ? entry : null;

    public DownloadEntry? Latest(bool completedOnly = false) =>
        _entries.Values.Where(e => !completedOnly || e.State == DownloadState.Completed).OrderByDescending(e => e.Started).FirstOrDefault();

    public IReadOnlyList<DownloadEntry> All() => [.. _entries.Values.OrderByDescending(e => e.Started)];
}

/// <summary>
/// Control Expansion v1 as one coherent surface: the backends of each new domain, the opaque references, the resource locks that let
/// independent resources run side by side, the download board and the results handed from the capability runtime back to the bridge.
/// Nothing in it runs a script, a shell or an installer: the backends do fixed, typed things.
/// </summary>
public sealed class ControlSuite
{
    private readonly Dictionary<ControlDomain, IControlBackend> _backends = [];

    public ControlSuite(ComputerControl computer, DesktopControl desktop, TimeProvider? time = null)
    {
        Computer = computer;
        Desktop = desktop;
        Time = time ?? TimeProvider.System;
        Refs = new ControlRefs(Time);
        var downloads = computer.Environment.Folders.TryGetValue("downloads", out var folder)
            ? folder
            : Path.Combine(computer.Environment.UserProfile, "Downloads");
        DownloadDirectory = Path.Combine(downloads, "JARVIS Downloads");
        Downloads = new DownloadBoard(DownloadDirectory, Time);
    }

    public ComputerControl Computer { get; }

    public DesktopControl Desktop { get; }

    public TimeProvider Time { get; }

    public ControlRefs Refs { get; }

    public DownloadBoard Downloads { get; }

    public string DownloadDirectory { get; }

    /// <summary>The reference of the tab the owner most recently worked in, so "this page" needs no id. Set by the browser backend.</summary>
    public string? ActiveTabReference { get; set; }

    public ResourceLocks Locks { get; } = new();

    public ControlResults Results { get; } = new();

    /// <summary>Installs a backend (the real ones at start-up, fakes in tests).</summary>
    public ControlSuite With(IControlBackend backend)
    {
        _backends[backend.Domain] = backend;
        return this;
    }

    public IControlBackend? Backend(ControlDomain domain) => _backends.GetValueOrDefault(domain);

    public ControlDecision Classify(ControlAction action) => ControlPolicy.Classify(action, this);
}
