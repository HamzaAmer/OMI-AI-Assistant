using System.Diagnostics;
using System.Text;

namespace Jarvis.Infrastructure.Computer;

public sealed record ListingResult(string Folder, IReadOnlyList<FileEntry> Entries, int Total, int Folders, int Files, bool Truncated, int Links);

public sealed record SearchQuery(
    string? Name, string? Extension, string Kind, IReadOnlyList<string> Roots, int? ModifiedWithinDays, EntrySort Sort, bool Descending, int Limit);

public sealed record SearchResult(IReadOnlyList<FileEntry> Entries, int Matched, int Visited, bool Truncated, int Skipped, int Dropped = 0);

public sealed record ItemInfo(
    string Path, string Name, string Location, bool IsDirectory, string Kind, long Bytes, int Files, int Folders, bool SizeIsPartial,
    DateTimeOffset Created, DateTimeOffset Modified, bool IsLink, bool IsExecutable, bool ReadOnly, bool Hidden);

public sealed record TextRead(bool Ok, string? Problem, string Text, bool Truncated, string Encoding, long FileBytes);

/// <summary>
/// The read-only side of computer control: listing, details, bounded search, bounded text reading and storage reports. Nothing here
/// changes anything. Results are small by construction (limits and budgets), never a dump of a disk; entries carry opaque handles so a
/// follow-up refers to exactly the item that was shown.
/// </summary>
public sealed class ComputerReads(ComputerEnvironment environment, PathPolicy policy, FileHandles handles, TimeProvider time)
{
    public const int DefaultListLimit = 30;
    public const int MaxListLimit = 100;
    public const int MaxTextCharacters = 8_000;
    public const int MaxTextBytes = 512 * 1024;
    public const int SearchEntryBudget = 300_000;
    public static readonly TimeSpan SearchTimeBudget = TimeSpan.FromSeconds(8);

    private static readonly Dictionary<string, string> KindByExtension = BuildKinds();

    public static string KindOf(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            return "folder";
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        return KindByExtension.TryGetValue(extension, out var kind) ? kind : extension.Length == 0 ? "file" : extension.TrimStart('.');
    }

    public ListingResult List(string folder, EntrySort sort, bool descending, int limit)
    {
        var entries = new List<(FileSystemInfo Info, bool Link)>();
        var truncated = false;
        var links = 0;
        foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", TreeWalker.Options))
        {
            if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System))
            {
                continue;
            }

            if (entries.Count >= 5000)
            {
                truncated = true;
                break;
            }

            var link = TreeWalker.IsLink(info);
            links += link ? 1 : 0;
            entries.Add((info, link));
        }

        var ordered = Order(entries, sort, descending).Take(Math.Clamp(limit, 1, MaxListLimit)).ToList();
        var result = ordered.Select(e => ToEntry(e.Info, e.Link)).ToList();
        return new ListingResult(
            folder,
            result,
            entries.Count,
            entries.Count(e => e.Info is DirectoryInfo),
            entries.Count(e => e.Info is FileInfo),
            truncated || entries.Count > result.Count,
            links);
    }

    private static IEnumerable<(FileSystemInfo Info, bool Link)> Order(List<(FileSystemInfo Info, bool Link)> entries, EntrySort sort, bool descending)
    {
        // Folders first for a name listing; by date or size everything is ordered together.
        return sort switch
        {
            EntrySort.Modified => descending ? entries.OrderByDescending(e => e.Info.LastWriteTimeUtc) : entries.OrderBy(e => e.Info.LastWriteTimeUtc),
            EntrySort.Size => descending
                ? entries.OrderByDescending(e => e.Info is FileInfo f ? SafeLength(f) : -1)
                : entries.OrderBy(e => e.Info is FileInfo f ? SafeLength(f) : -1),
            _ => (descending
                ? entries.OrderBy(e => e.Info is DirectoryInfo ? 0 : 1).ThenByDescending(e => e.Info.Name, StringComparer.OrdinalIgnoreCase)
                : entries.OrderBy(e => e.Info is DirectoryInfo ? 0 : 1).ThenBy(e => e.Info.Name, StringComparer.OrdinalIgnoreCase)),
        };
    }

    private static long SafeLength(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private FileEntry ToEntry(FileSystemInfo info, bool link)
    {
        var isDirectory = info is DirectoryInfo;
        return new FileEntry(
            handles.Issue(info.FullName),
            info.Name,
            Path.GetDirectoryName(info.FullName) ?? string.Empty,
            isDirectory,
            info is FileInfo f ? SafeLength(f) : 0,
            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
            link,
            link ? "link" : KindOf(info.FullName, isDirectory));
    }

    public ItemInfo Info(string path, CancellationToken cancellationToken)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        var isDirectory = info is DirectoryInfo;
        var link = TreeWalker.IsLink(info);
        var summary = isDirectory && !link
            ? TreeWalker.Summarize(path, FileOperations.FingerprintEntryCap, FileOperations.FingerprintBudget, cancellationToken)
            : new TreeSummary(isDirectory ? 0 : 1, 0, info is FileInfo f ? SafeLength(f) : 0, false, 0, 0);
        return new ItemInfo(
            path,
            info.Name,
            Path.GetDirectoryName(path) ?? string.Empty,
            isDirectory,
            link ? "link" : KindOf(path, isDirectory),
            summary.Bytes,
            summary.Files,
            summary.Folders,
            summary.Truncated,
            new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero),
            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
            link,
            !isDirectory && PathPolicy.IsExecutable(path),
            (info.Attributes & FileAttributes.ReadOnly) != 0,
            (info.Attributes & FileAttributes.Hidden) != 0);
    }

    /// <summary>
    /// Bounded deterministic search by name tokens, extension, kind and recency, over the given roots (the owner's folders by default).
    /// It never follows links, never enters places the path policy keeps closed, skips system and application-data folders when a whole
    /// drive is searched, and stops at an entry or time budget and says so.
    /// </summary>
    public SearchResult Search(SearchQuery query, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var tokens = (query.Name ?? string.Empty).Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(t => t.ToLowerInvariant()).ToArray();
        var extension = query.Extension?.Trim().TrimStart('.').ToLowerInvariant();
        var cutoff = query.ModifiedWithinDays is { } days ? time.GetUtcNow().UtcDateTime.AddDays(-days) : (DateTime?)null;
        var wantFiles = query.Kind is "file" or "any";
        var wantFolders = query.Kind is "folder" or "any";
        var limit = Math.Clamp(query.Limit, 1, MaxListLimit);

        var matched = 0;
        var visited = 0;
        var skipped = 0;
        var truncated = false;
        var top = new PriorityQueue<FileSystemInfo, (long Key, string Name)>(Comparer<(long Key, string Name)>.Create((a, b) =>
        {
            var byKey = a.Key.CompareTo(b.Key);
            return byKey != 0 ? byKey : string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase);
        }));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in query.Roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var wholeDrive = Path.GetPathRoot(root) is { } driveRoot && PathPolicy.Key(driveRoot) == PathPolicy.Key(root);
            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((root, 0));
            while (pending.Count > 0 && !truncated)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (directory, depth) = pending.Pop();
                List<FileSystemInfo> entries;
                try
                {
                    entries = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos("*", TreeWalker.Options)];
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    skipped++;
                    continue;
                }

                foreach (var entry in entries)
                {
                    if (visited >= SearchEntryBudget || clock.Elapsed > SearchTimeBudget)
                    {
                        truncated = true;
                        break;
                    }

                    visited++;
                    if (TreeWalker.IsLink(entry))
                    {
                        continue;
                    }

                    var isDirectory = entry is DirectoryInfo;
                    if (isDirectory)
                    {
                        if (depth < 10 && policy.Evaluate(entry.FullName, PathUse.List) == PathVerdict.Allowed
                            && !(wholeDrive && IsBulkSystemFolder(entry.FullName)))
                        {
                            pending.Push((entry.FullName, depth + 1));
                        }
                        else
                        {
                            skipped++;
                        }
                    }

                    if ((isDirectory && !wantFolders) || (!isDirectory && !wantFiles))
                    {
                        continue;
                    }

                    if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System))
                    {
                        continue;
                    }

                    var lower = entry.Name.ToLowerInvariant();
                    if (tokens.Any(t => !lower.Contains(t)))
                    {
                        continue;
                    }

                    if (extension is { Length: > 0 } && (isDirectory || !string.Equals(entry.Extension.TrimStart('.'), extension, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    if (cutoff is { } since && entry.LastWriteTimeUtc < since)
                    {
                        continue;
                    }

                    if (!seen.Add(entry.FullName))
                    {
                        continue;
                    }

                    matched++;
                    long key = query.Sort switch
                    {
                        EntrySort.Size => entry is FileInfo f ? SafeLength(f) : -1,
                        EntrySort.Modified => entry.LastWriteTimeUtc.Ticks,
                        _ => 0,
                    };

                    // The heap keeps the best <limit> entries: its smallest is evicted first.
                    var priority = (query.Descending || query.Sort == EntrySort.Name ? key : -key, entry.Name);
                    top.Enqueue(entry, priority);
                    if (top.Count > limit)
                    {
                        top.Dequeue();
                    }
                }
            }

            if (truncated)
            {
                break;
            }
        }

        var chosen = new List<FileSystemInfo>();
        while (top.Count > 0)
        {
            chosen.Add(top.Dequeue());
        }

        // Containment is checked in code on every result: whatever the traversal did, nothing outside the requested roots is returned.
        var canonicalRoots = query.Roots.Select(r => Path.GetFullPath(r)).ToList();
        var dropped = chosen.RemoveAll(i => !canonicalRoots.Any(r => PathPolicy.IsUnder(Path.GetFullPath(i.FullName), r)));

        IEnumerable<FileSystemInfo> ordered = query.Sort switch
        {
            EntrySort.Name => chosen.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            EntrySort.Size => query.Descending ? chosen.OrderByDescending(i => i is FileInfo f ? SafeLength(f) : -1) : chosen.OrderBy(i => i is FileInfo f ? SafeLength(f) : -1),
            _ => query.Descending ? chosen.OrderByDescending(i => i.LastWriteTimeUtc) : chosen.OrderBy(i => i.LastWriteTimeUtc),
        };
        return new SearchResult([.. ordered.Select(i => ToEntry(i, false))], matched, visited, truncated, skipped, dropped);
    }

    private bool IsBulkSystemFolder(string path) =>
        environment.ProtectedRoots.Any(r => PathPolicy.IsUnder(path, r))
        || environment.NoMutationRoots.Any(r => PathPolicy.IsUnder(path, r) && !PathPolicy.IsUnder(path, environment.TempDirectory))
        || PathPolicy.Key(path).EndsWith("\\WINDOWS.OLD", StringComparison.Ordinal);

    /// <summary>
    /// Reads at most <paramref name="maxCharacters"/> of a plain-text or source file. Binary content is never decoded as text.
    /// The caller has already checked that the path may be read.
    /// </summary>
    public TextRead ReadText(string path, int maxCharacters)
    {
        try
        {
            var length = new FileInfo(path).Length;
            var count = (int)Math.Min(length, MaxTextBytes);
            var buffer = new byte[count];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var total = 0;
                while (total < count)
                {
                    var read = stream.Read(buffer, total, count - total);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                if (total < count)
                {
                    Array.Resize(ref buffer, total);
                }
            }

            if (buffer.Length == 0)
            {
                return new TextRead(true, null, string.Empty, false, "utf-8", 0);
            }

            var (encoding, bomLength) = DetectEncoding(buffer);
            if (encoding is null)
            {
                return new TextRead(false, "هذا ملف ثنائي (ليس نصاً)، لذلك لا أعرض محتواه.", string.Empty, false, "binary", length);
            }

            var text = encoding.GetString(buffer, bomLength, buffer.Length - bomLength);
            var limit = Math.Clamp(maxCharacters, 1, MaxTextCharacters);
            var cut = text.Length > limit;
            return new TextRead(true, null, cut ? text[..limit] : text, cut || length > MaxTextBytes, encoding.WebName, length);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return new TextRead(false, "ما قدرتش أقرأ هذا الملف (صلاحيات أو مستخدم من برنامج آخر).", string.Empty, false, string.Empty, 0);
        }
    }

    private static (Encoding? Encoding, int BomLength) DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (new UTF8Encoding(false), 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode, 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode, 2);
        }

        var sample = Math.Min(bytes.Length, 8192);
        var control = 0;
        for (var i = 0; i < sample; i++)
        {
            if (bytes[i] == 0)
            {
                return (null, 0);
            }

            if (bytes[i] < 9 || (bytes[i] > 13 && bytes[i] < 32))
            {
                control++;
            }
        }

        if (control * 100 > sample * 5)
        {
            return (null, 0);
        }

        try
        {
            var strict = new UTF8Encoding(false, true);
            _ = strict.GetString(bytes, 0, bytes.Length);
            return (new UTF8Encoding(false), 0);
        }
        catch (DecoderFallbackException)
        {
            // A cut multi-byte sequence at the end of a truncated read is still UTF-8: decode leniently when the start is valid.
            var head = bytes.Length - 4 > 0 ? bytes[..^4] : bytes;
            try
            {
                _ = new UTF8Encoding(false, true).GetString(head);
                return (new UTF8Encoding(false), 0);
            }
            catch (DecoderFallbackException)
            {
                return (Encoding.Latin1, 0);
            }
        }
    }

    private static Dictionary<string, string> BuildKinds()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string kind, params string[] extensions)
        {
            foreach (var extension in extensions)
            {
                map[extension] = kind;
            }
        }

        Add("image", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg", ".heic", ".tif", ".tiff", ".ico");
        Add("video", ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v");
        Add("audio", ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma");
        Add("document", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".rtf");
        Add("text", ".txt", ".md", ".log", ".csv", ".json", ".xml", ".yaml", ".yml", ".ini", ".cfg");
        Add("code", ".cs", ".js", ".ts", ".py", ".java", ".cpp", ".c", ".h", ".go", ".rs", ".html", ".css", ".sql", ".sh");
        Add("archive", ".zip", ".rar", ".7z", ".tar", ".gz");
        Add("program", ".exe", ".msi", ".bat", ".cmd", ".ps1", ".lnk");
        return map;
    }
}
