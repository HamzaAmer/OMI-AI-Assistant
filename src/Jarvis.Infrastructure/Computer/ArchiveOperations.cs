using System.IO.Compression;

namespace Jarvis.Infrastructure.Computer;

public sealed record ArchiveEntryInfo(string Name, long Size, long CompressedSize, bool IsDirectory);

public sealed record ArchiveListing(IReadOnlyList<ArchiveEntryInfo> Entries, int Total, long UncompressedBytes, bool Truncated, string? Problem);

/// <summary>
/// ZIP creation, inspection and extraction with the .NET archive APIs (no external program). Extraction is defensive: every entry is
/// resolved against the destination and refused if it would land outside it (Zip Slip), the declared size and compression ratio are
/// bounded, nothing is overwritten unless that was authorized, and a failed extraction removes only what it created. Archives are
/// written to a temporary name and renamed into place, so a half-written archive never appears under the final name.
/// </summary>
public sealed class ArchiveOperations(PathPolicy policy)
{
    public const int MaxEntries = 100_000;
    public const long MaxExtractedBytes = 20L * 1024 * 1024 * 1024;
    public const long SuspiciousRatio = 1000;
    public const int BufferBytes = 1024 * 1024;

    public ArchiveListing List(string zipPath, int max)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var all = archive.Entries;
            var listed = all.Take(max)
                .Select(e => new ArchiveEntryInfo(e.FullName, e.Length, e.CompressedLength, e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')))
                .ToList();
            return new ArchiveListing(listed, all.Count, all.Sum(e => e.Length), all.Count > max, null);
        }
        catch (Exception failure) when (failure is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new ArchiveListing([], 0, 0, false, "الملف المضغوط تالف أو لا يمكن قراءته.");
        }
    }

    public ComputerOutcome Create(IReadOnlyList<string> sources, string zipPath, OperationProgress progress, CancellationToken cancellationToken)
    {
        var temporary = zipPath + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
        try
        {
            if (File.Exists(zipPath) || Directory.Exists(zipPath))
            {
                return new ComputerOutcome(ComputerStatus.Conflict, "ملف ZIP بهذا الاسم موجود بالفعل.");
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<(string File, string Entry, bool IsDirectory)>();
            var skippedLinks = 0;
            foreach (var source in sources)
            {
                var rootName = Path.GetFileName(source.TrimEnd('\\'));
                if (!names.Add(rootName))
                {
                    return new ComputerOutcome(ComputerStatus.Conflict, $"يوجد عنصران بنفس الاسم \"{rootName}\" ولا يمكن وضعهما في نفس الملف المضغوط.");
                }

                if (File.Exists(source))
                {
                    entries.Add((source, rootName, false));
                    continue;
                }

                entries.Add((source, rootName + "/", true));
                var pending = new Stack<string>();
                pending.Push(source);
                while (pending.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var directory = pending.Pop();
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", TreeWalker.Options))
                    {
                        if (TreeWalker.IsLink(entry) || policy.Evaluate(entry.FullName, PathUse.Read) != PathVerdict.Allowed)
                        {
                            skippedLinks++;
                            continue;
                        }

                        var relative = rootName + "/" + Path.GetRelativePath(source, entry.FullName).Replace('\\', '/');
                        if (entry is DirectoryInfo)
                        {
                            entries.Add((entry.FullName, relative + "/", true));
                            pending.Push(entry.FullName);
                        }
                        else
                        {
                            entries.Add((entry.FullName, relative, false));
                        }
                    }
                }
            }

            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var buffer = new byte[BufferBytes];
                foreach (var (file, entryName, isDirectory) in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (isDirectory)
                    {
                        archive.CreateEntry(entryName);
                        continue;
                    }

                    var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                    entry.LastWriteTime = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero).ToLocalTime();
                    using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var output = entry.Open();
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                        progress.AddBytes(read);
                    }

                    progress.ItemDone();
                }
            }

            File.Move(temporary, zipPath, overwrite: false);
            var size = new FileInfo(zipPath).Length;
            var note = skippedLinks > 0 ? $" (تجاوزت {skippedLinks} رابطاً أو عنصراً غير مسموح)" : string.Empty;
            return new ComputerOutcome(ComputerStatus.Done, "تم إنشاء ملف ZIP" + note, entries.Count(e => !e.IsDirectory), entries.Count, size, zipPath);
        }
        catch (OperationCanceledException)
        {
            TryDelete(temporary);
            return new ComputerOutcome(ComputerStatus.Cancelled, "تم إلغاء الضغط ولم يُنشأ شيء.");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TryDelete(temporary);
            return FileOperations.FromException(failure, "الضغط");
        }
    }

    public ComputerOutcome Extract(
        string zipPath, string destination, bool overwrite, long freeBytes, OperationProgress progress, CancellationToken cancellationToken)
    {
        var created = new List<string>();
        var createdDirectories = new List<string>();
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entries = archive.Entries;
            if (entries.Count > MaxEntries)
            {
                return new ComputerOutcome(ComputerStatus.Refused, "الملف المضغوط يحتوي على عدد كبير جداً من العناصر.");
            }

            long declared = 0;
            foreach (var entry in entries)
            {
                declared += entry.Length;
                if (entry.Length > 100L * 1024 * 1024 && entry.Length / Math.Max(1, entry.CompressedLength) > SuspiciousRatio)
                {
                    return new ComputerOutcome(ComputerStatus.Refused, "هذا الملف المضغوط يبدو خطيراً (نسبة ضغط غير طبيعية)، لذلك لم أفكّه.");
                }
            }

            var archiveBytes = Math.Max(1, new FileInfo(zipPath).Length);
            if (declared > MaxExtractedBytes || (declared > 1024L * 1024 * 1024 && declared / archiveBytes > SuspiciousRatio))
            {
                return new ComputerOutcome(ComputerStatus.Refused, "حجم محتوى هذا الملف المضغوط كبير بشكل غير معقول، لذلك لم أفكّه.");
            }

            if (declared > freeBytes)
            {
                return new ComputerOutcome(ComputerStatus.NoSpace, "المساحة غير كافية لفك هذا الملف المضغوط.");
            }

            var root = Path.GetFullPath(destination).TrimEnd('\\');
            var plan = new List<(ZipArchiveEntry Entry, string Target, bool IsDirectory)>();
            var conflicts = 0;
            foreach (var entry in entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                var isDirectory = name.EndsWith('/');
                if (name.Length == 0 || name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(s => s == ".."))
                {
                    return new ComputerOutcome(ComputerStatus.Refused, "الملف المضغوط يحتوي مساراً خطيراً (يحاول الخروج من مجلد الوجهة)، لذلك لم أفكّه.");
                }

                var target = PathPolicy.Normalize(Path.Combine(root, name.Replace('/', '\\')), out _);
                if (target is null || !PathPolicy.IsUnder(target, root) || PathPolicy.Key(target) == PathPolicy.Key(root))
                {
                    return new ComputerOutcome(ComputerStatus.Refused, "الملف المضغوط يحتوي مساراً خطيراً أو اسماً غير صالح، لذلك لم أفكّه.");
                }

                if (!isDirectory && (File.Exists(target) || Directory.Exists(target)))
                {
                    conflicts++;
                }

                plan.Add((entry, target, isDirectory));
            }

            if (conflicts > 0 && !overwrite)
            {
                return new ComputerOutcome(ComputerStatus.Conflict, $"يوجد {conflicts} ملف بنفس الاسم في وجهة الفك. لم أفك شيئاً.");
            }

            if (!Directory.Exists(root))
            {
                Directory.CreateDirectory(root);
                createdDirectories.Add(root);
            }

            var buffer = new byte[BufferBytes];
            foreach (var (entry, target, isDirectory) in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (isDirectory)
                {
                    if (!Directory.Exists(target))
                    {
                        Directory.CreateDirectory(target);
                        createdDirectories.Add(target);
                    }

                    continue;
                }

                var parent = Path.GetDirectoryName(target)!;
                if (!Directory.Exists(parent))
                {
                    Directory.CreateDirectory(parent);
                    createdDirectories.Add(parent);
                }

                var existed = File.Exists(target);
                using (var input = entry.Open())
                using (var output = new FileStream(target, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (!existed)
                    {
                        created.Add(target);
                    }

                    long written = 0;
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        written += read;
                        if (written > entry.Length + 1024)
                        {
                            throw new InvalidDataException("An entry is larger than it declared.");
                        }

                        output.Write(buffer, 0, read);
                        progress.AddBytes(read);
                    }
                }

                File.SetLastWriteTime(target, entry.LastWriteTime.LocalDateTime);
                progress.ItemDone();
            }

            return new ComputerOutcome(ComputerStatus.Done, "تم فك الملف المضغوط", plan.Count(p => !p.IsDirectory), plan.Count, declared, root);
        }
        catch (OperationCanceledException)
        {
            Rollback(created, createdDirectories);
            return new ComputerOutcome(ComputerStatus.Cancelled, "تم إلغاء الفك وأُزيل ما فُكّ.");
        }
        catch (InvalidDataException)
        {
            Rollback(created, createdDirectories);
            return new ComputerOutcome(ComputerStatus.Failed, "الملف المضغوط تالف، ولم يتغير شيء.");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Rollback(created, createdDirectories);
            return FileOperations.FromException(failure, "فك الضغط");
        }
    }

    private static void Rollback(List<string> files, List<string> directories)
    {
        foreach (var file in files)
        {
            TryDelete(file);
        }

        foreach (var directory in directories.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // Left in place; it is empty or in use, which is harmless.
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // A temporary file that cannot be removed now is only clutter.
        }
    }
}
