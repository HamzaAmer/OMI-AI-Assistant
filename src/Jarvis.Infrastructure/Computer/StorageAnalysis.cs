using System.Diagnostics;

namespace Jarvis.Infrastructure.Computer;

public sealed record TreeSummary(int Files, int Folders, long Bytes, bool Truncated, int Skipped, int Links)
{
    public int Entries => Files + Folders;
}

/// <summary>
/// Bounded, link-safe walking of a folder tree. Symbolic links and junctions are counted and never entered, so a cycle or a link into a
/// protected place cannot be followed; unreadable folders are skipped and counted; the walk stops at an entry or time budget and says so.
/// </summary>
public static class TreeWalker
{
    public static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    public static bool IsLink(FileSystemInfo info)
    {
        if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            return false;
        }

        try
        {
            return info.LinkTarget is not null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Counts what is inside <paramref name="path"/> (a file counts as one file). Never follows links.</summary>
    public static TreeSummary Summarize(string path, int maxEntries, TimeSpan budget, CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            try
            {
                return new TreeSummary(1, 0, new FileInfo(path).Length, false, 0, 0);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                return new TreeSummary(1, 0, 0, false, 1, 0);
            }
        }

        var clock = Stopwatch.StartNew();
        int files = 0, folders = 0, skipped = 0, links = 0;
        long bytes = 0;
        var truncated = false;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.Count > 0 && !truncated)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Options).ToList();
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                skipped++;
                continue;
            }

            foreach (var entry in entries)
            {
                if (files + folders >= maxEntries || clock.Elapsed > budget)
                {
                    truncated = true;
                    break;
                }

                if (IsLink(entry))
                {
                    links++;
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    folders++;
                    pending.Push(entry.FullName);
                }
                else if (entry is FileInfo file)
                {
                    files++;
                    try
                    {
                        bytes += file.Length;
                    }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                    {
                        skipped++;
                    }
                }
            }
        }

        return new TreeSummary(files, folders, bytes, truncated, skipped, links);
    }
}

public sealed record SizedEntry(string Path, bool IsDirectory, long Bytes, int Files, DateTimeOffset Modified);

public sealed record StorageScan(
    IReadOnlyList<SizedEntry> LargestFiles, IReadOnlyList<SizedEntry> LargestFolders, long TotalBytes, int FilesScanned, int Skipped, bool Truncated,
    int Dropped = 0);

/// <summary>
/// Read-only storage intelligence: what takes space under a root. It walks with a budget, does not follow links, does not enter places
/// the path policy keeps closed, and never changes anything. A scan that hit its budget says so, so an answer is never presented as
/// complete when it is not.
/// </summary>
public sealed class StorageAnalysis(PathPolicy policy)
{
    public StorageScan Scan(string root, int top, TimeSpan budget, int maxEntries, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var largestFiles = new PriorityQueue<SizedEntry, long>();
        var children = new Dictionary<string, (long Bytes, int Files, DateTimeOffset Modified)>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        var scanned = 0;
        var skipped = 0;
        var truncated = false;

        // Every pending folder remembers which immediate child of the root it belongs to ("" for files directly in the root).
        var pending = new Stack<(string Directory, string Child)>();
        pending.Push((root, string.Empty));
        while (pending.Count > 0 && !truncated)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (directory, child) = pending.Pop();
            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", TreeWalker.Options).ToList();
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                skipped++;
                continue;
            }

            foreach (var entry in entries)
            {
                if (scanned >= maxEntries || clock.Elapsed > budget)
                {
                    truncated = true;
                    break;
                }

                if (TreeWalker.IsLink(entry))
                {
                    skipped++;
                    continue;
                }

                if (entry is DirectoryInfo folder)
                {
                    var verdict = policy.Evaluate(folder.FullName, PathUse.List);
                    if (verdict != PathVerdict.Allowed)
                    {
                        skipped++;
                        continue;
                    }

                    var owner = child.Length == 0 ? folder.FullName : child;
                    if (child.Length == 0)
                    {
                        children[owner] = (0, 0, folder.LastWriteTimeUtc);
                    }

                    pending.Push((folder.FullName, owner));
                    continue;
                }

                if (entry is not FileInfo file)
                {
                    continue;
                }

                long length;
                try
                {
                    length = file.Length;
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    skipped++;
                    continue;
                }

                scanned++;
                total += length;
                if (child.Length > 0)
                {
                    var current = children[child];
                    children[child] = (current.Bytes + length, current.Files + 1, current.Modified);
                }

                largestFiles.Enqueue(new SizedEntry(file.FullName, false, length, 1, file.LastWriteTimeUtc), length);
                if (largestFiles.Count > top)
                {
                    largestFiles.Dequeue();
                }
            }
        }

        var files = new List<SizedEntry>();
        while (largestFiles.Count > 0)
        {
            files.Add(largestFiles.Dequeue());
        }

        files.Reverse();
        var folders = children
            .Select(p => new SizedEntry(p.Key, true, p.Value.Bytes, p.Value.Files, p.Value.Modified))
            .OrderByDescending(e => e.Bytes)
            .Take(top)
            .ToList();
        // Containment is checked in code on every result: only items canonically inside the requested root are returned.
        var canonicalRoot = Path.GetFullPath(root);
        var dropped = files.RemoveAll(f => !PathPolicy.IsUnder(Path.GetFullPath(f.Path), canonicalRoot))
                      + folders.RemoveAll(f => !PathPolicy.IsUnder(Path.GetFullPath(f.Path), canonicalRoot));
        return new StorageScan(files, folders, total, scanned, skipped, truncated, dropped);
    }
}
