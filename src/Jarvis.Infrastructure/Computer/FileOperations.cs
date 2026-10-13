using System.Text;
using Jarvis.Infrastructure.Apps;

namespace Jarvis.Infrastructure.Computer;

/// <summary>What the operations need from the rest of the composition for one execution.</summary>
public sealed record ComputerExecutionContext(IApplicationCatalog? Catalog, Func<string, long?> WindowHandleOf, IOwnerDelivery? Delivery);

/// <summary>
/// Carries out one validated <see cref="ComputerAction"/> against the filesystem and reports exactly what happened. It is only ever
/// called by the Capability Runtime after Policy and Audit, and it checks again at the moment of acting: the path policy, that every
/// source is still the item that was shown or approved, that nothing is overwritten unless that was authorized, and free space. A
/// failure rolls back only what this operation itself created, so the answer is always either "done", "nothing changed" or an exact
/// partial result. It never runs a program, never follows a link and never takes a command.
/// </summary>
public sealed class FileOperations(
    PathPolicy policy, ComputerPlatform platform, ProgressBoard board, OwnWorkLedger ledger, ArchiveOperations archives)
{
    public const int FingerprintEntryCap = 20_000;
    public static readonly TimeSpan FingerprintBudget = TimeSpan.FromSeconds(3);
    public const int BufferBytes = 1024 * 1024;
    public const long SpaceMarginBytes = 64L * 1024 * 1024;

    public ComputerOutcome Execute(ComputerAction action, ComputerExecutionContext context, CancellationToken cancellationToken)
    {
        try
        {
            return action.Operation switch
            {
                ComputerOperation.CreateFolder => CreateFolder(action),
                ComputerOperation.WriteText => WriteText(action),
                ComputerOperation.AppendText => AppendText(action),
                ComputerOperation.ReplaceText => ReplaceText(action),
                ComputerOperation.Copy => Copy(action, cancellationToken),
                ComputerOperation.Move => Move(action, cancellationToken),
                ComputerOperation.Rename => Rename(action),
                ComputerOperation.Recycle => Recycle(action),
                ComputerOperation.DeletePermanent => DeletePermanent(action),
                ComputerOperation.RestoreRecycled => Restore(action),
                ComputerOperation.EmptyRecycleBin => EmptyBin(),
                ComputerOperation.ArchiveCreate => CreateArchive(action, cancellationToken),
                ComputerOperation.ArchiveExtract => ExtractArchive(action, cancellationToken),
                ComputerOperation.OpenItem or ComputerOperation.OpenFolder or ComputerOperation.RevealItem or ComputerOperation.OpenWith => Open(action, context),
                ComputerOperation.Screenshot => Screenshot(action, context),
                ComputerOperation.SendFile => Send(action, context, cancellationToken),
                _ => new ComputerOutcome(ComputerStatus.Refused, "عملية غير مدعومة."),
            };
        }
        catch (OperationCanceledException)
        {
            return new ComputerOutcome(ComputerStatus.Cancelled, "تم إلغاء العملية.");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return FromException(failure, "العملية");
        }
    }

    // ------------------------------------------------------------------ shared helpers

    public static ComputerOutcome FromException(Exception failure, string verb)
    {
        var code = failure.HResult & 0xFFFF;
        return failure switch
        {
            UnauthorizedAccessException => new ComputerOutcome(ComputerStatus.AccessDenied, "ما قدرتش أقرأ أو أغيّر هذا المكان بسبب صلاحيات Windows."),
            FileNotFoundException or DirectoryNotFoundException => new ComputerOutcome(ComputerStatus.NotFound, "ما لقيت الملف أو المجلد."),
            PathTooLongException => new ComputerOutcome(ComputerStatus.Failed, "المسار طويل جداً."),
            IOException when code is 0x20 or 0x21 => new ComputerOutcome(ComputerStatus.InUse, "الملف مستخدم من برنامج آخر الآن."),
            IOException when code is 0x27 or 0x70 => new ComputerOutcome(ComputerStatus.NoSpace, "المساحة غير كافية لإكمال العملية."),
            IOException when code is 0x50 or 0xB7 => new ComputerOutcome(ComputerStatus.Conflict, "الملف موجود بالفعل في المكان الجديد."),
            _ => new ComputerOutcome(ComputerStatus.Failed, $"تعذّر إكمال {verb}، ولم يتغير شيء."),
        };
    }

    /// <summary>The state of one item right now, bounded. Null if it does not exist.</summary>
    public static ComputerItem? Fingerprint(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            if (File.Exists(path))
            {
                var file = new FileInfo(path);
                return new ComputerItem(path, false, file.Length, 1, file.LastWriteTimeUtc.Ticks);
            }

            if (Directory.Exists(path))
            {
                var summary = TreeWalker.Summarize(path, FingerprintEntryCap, FingerprintBudget, cancellationToken);
                return new ComputerItem(path, true, summary.Bytes, summary.Files, new DirectoryInfo(path).LastWriteTimeUtc.Ticks);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    private ComputerOutcome? Revalidate(IEnumerable<ComputerItem> items, CancellationToken cancellationToken)
    {
        foreach (var item in items)
        {
            var live = Fingerprint(item.Path, cancellationToken);
            if (live is null)
            {
                return new ComputerOutcome(ComputerStatus.NotFound, $"\"{item.Name}\" ما عاد موجوداً.");
            }

            if (live.IsDirectory != item.IsDirectory || live.Size != item.Size || live.Count != item.Count || live.ModifiedTicks != item.ModifiedTicks)
            {
                return new ComputerOutcome(ComputerStatus.Changed, $"\"{item.Name}\" تغيّر منذ أن عرضته أو وافقت عليه. لم أغيّر شيئاً، اطلب مرة ثانية.");
            }

            if (PathPolicy.IsLink(item.Path))
            {
                return new ComputerOutcome(ComputerStatus.Refused, $"\"{item.Name}\" رابط (shortcut/junction)، ولا أتعامل معه.");
            }
        }

        return null;
    }

    public ComputerOutcome? CheckPaths(ComputerAction action)
    {
        foreach (var item in action.Sources)
        {
            var use = action.Operation is ComputerOperation.Copy or ComputerOperation.ArchiveCreate or ComputerOperation.ArchiveExtract
                or ComputerOperation.SendFile or ComputerOperation.OpenItem or ComputerOperation.OpenWith ? PathUse.Read
                : action.Operation is ComputerOperation.OpenFolder or ComputerOperation.RevealItem ? PathUse.List : PathUse.Mutate;
            var verdict = policy.Evaluate(item.Path, use);
            if (verdict != PathVerdict.Allowed)
            {
                return new ComputerOutcome(ComputerStatus.Refused, PathPolicy.Reason(verdict));
            }
        }

        if (action.Destination.Length > 0 && action.Operation != ComputerOperation.OpenWith)
        {
            var verdict = policy.Evaluate(action.Destination, PathUse.Write);
            if (verdict != PathVerdict.Allowed)
            {
                return new ComputerOutcome(ComputerStatus.Refused, PathPolicy.Reason(verdict));
            }

            if (policy.HasLinkAncestor(action.Destination))
            {
                return new ComputerOutcome(ComputerStatus.Refused, "المسار يمر عبر رابط (junction)، ولا أتعامل معه.");
            }
        }

        return null;
    }

    public static string UniqueName(string directory, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var candidate = Path.Combine(directory, name);
        for (var i = 2; File.Exists(candidate) || Directory.Exists(candidate); i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
        }

        return candidate;
    }

    private static (long Bytes, int Files) Totals(IEnumerable<ComputerItem> items) => (items.Sum(i => i.Size), items.Sum(i => i.Count));

    // ------------------------------------------------------------------ create and write

    private ComputerOutcome CreateFolder(ComputerAction action)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (File.Exists(action.Destination) || Directory.Exists(action.Destination))
        {
            return new ComputerOutcome(ComputerStatus.Conflict, "المجلد أو الملف موجود بالفعل.");
        }

        if (Path.GetDirectoryName(action.Destination) is not { } parent || !Directory.Exists(parent))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "المجلد الذي تريد الإنشاء فيه غير موجود.");
        }

        Directory.CreateDirectory(action.Destination);
        return new ComputerOutcome(ComputerStatus.Done, "تم إنشاء المجلد", 1, 1, 0, action.Destination);
    }

    private ComputerOutcome WriteText(ComputerAction action)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (PathPolicy.IsExecutable(action.Destination))
        {
            return new ComputerOutcome(ComputerStatus.Refused, "لا أنشئ ملفات تنفيذية أو سكربتات.");
        }

        if (Path.GetDirectoryName(action.Destination) is not { } parent || !Directory.Exists(parent))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "المجلد الذي تريد الإنشاء فيه غير موجود.");
        }

        try
        {
            using var stream = new FileStream(action.Destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var bytes = new UTF8Encoding(false).GetBytes(action.Text);
            stream.Write(bytes, 0, bytes.Length);
        }
        catch (IOException) when (File.Exists(action.Destination))
        {
            return new ComputerOutcome(ComputerStatus.Conflict, "الملف موجود بالفعل. لم أستبدله.");
        }

        ledger.Created(action.Destination);
        return new ComputerOutcome(ComputerStatus.Done, "تم إنشاء الملف", 1, 1, action.Text.Length, action.Destination);
    }

    private ComputerOutcome AppendText(ComputerAction action)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (PathPolicy.IsExecutable(action.Destination))
        {
            return new ComputerOutcome(ComputerStatus.Refused, "لا أعدّل ملفات تنفيذية أو سكربتات.");
        }

        if (!File.Exists(action.Destination))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "الملف غير موجود.");
        }

        File.AppendAllText(action.Destination, action.Text, new UTF8Encoding(false));
        return new ComputerOutcome(ComputerStatus.Done, "تمت إضافة النص", 1, 1, action.Text.Length, action.Destination);
    }

    private ComputerOutcome ReplaceText(ComputerAction action)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (PathPolicy.IsExecutable(action.Destination))
        {
            return new ComputerOutcome(ComputerStatus.Refused, "لا أعدّل ملفات تنفيذية أو سكربتات.");
        }

        if (!File.Exists(action.Destination))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "الملف غير موجود.");
        }

        if (action.Sources.Count == 1 && Revalidate(action.Sources, CancellationToken.None) is { } changed)
        {
            return changed;
        }

        var temporary = action.Destination + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
        try
        {
            File.WriteAllText(temporary, action.Text, new UTF8Encoding(false));
            File.Move(temporary, action.Destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        return new ComputerOutcome(ComputerStatus.Done, "تم استبدال محتوى الملف", 1, 1, action.Text.Length, action.Destination);
    }

    // ------------------------------------------------------------------ copy and move

    private (List<(ComputerItem Source, string Target)> Targets, ComputerOutcome? Problem) PlanTargets(ComputerAction action)
    {
        var targets = new List<(ComputerItem, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in action.Sources)
        {
            var target = action.Argument switch
            {
                "as" => action.Destination,
                "into-keep" => UniqueNameIn(Path.Combine(action.Destination, source.Name), seen),
                _ => Path.Combine(action.Destination, source.Name),
            };
            if (action.Argument == "as" && action.Sources.Count != 1)
            {
                return (targets, new ComputerOutcome(ComputerStatus.Refused, "عدة عناصر تحتاج مجلد وجهة موجوداً."));
            }

            if (!seen.Add(target))
            {
                return (targets, new ComputerOutcome(ComputerStatus.Conflict, $"عنصران بنفس الاسم \"{source.Name}\" سيذهبان إلى نفس المكان."));
            }

            if (source.IsDirectory && PathPolicy.IsUnder(target, source.Path))
            {
                return (targets, new ComputerOutcome(ComputerStatus.Refused, "لا يمكن وضع مجلد داخل نفسه."));
            }

            targets.Add((source, target));
        }

        return (targets, null);
    }

    private static string UniqueNameIn(string desired, HashSet<string> claimed)
    {
        var directory = Path.GetDirectoryName(desired)!;
        var name = Path.GetFileName(desired);
        var candidate = desired;
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var i = 2; File.Exists(candidate) || Directory.Exists(candidate) || claimed.Contains(candidate); i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
        }

        return candidate;
    }

    private ComputerOutcome Copy(ComputerAction action, CancellationToken cancellationToken)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (Revalidate(action.Sources, cancellationToken) is { } changed)
        {
            return changed;
        }

        var (targets, problem) = PlanTargets(action);
        if (problem is not null)
        {
            return problem;
        }

        var destinationRoot = action.Argument == "as" ? Path.GetDirectoryName(action.Destination)! : action.Destination;
        if (!Directory.Exists(destinationRoot))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "مجلد الوجهة غير موجود.");
        }

        if (!action.Overwrite && targets.Any(t => File.Exists(t.Target) || Directory.Exists(t.Target)))
        {
            return new ComputerOutcome(ComputerStatus.Conflict, "الملف موجود بالفعل في المكان الجديد. لم أنسخ شيئاً.");
        }

        var (bytes, files) = Totals(action.Sources);
        if (platform.Volumes.FreeBytes(destinationRoot) is { } free && bytes + SpaceMarginBytes > free)
        {
            return new ComputerOutcome(ComputerStatus.NoSpace, "المساحة غير كافية لإكمال النسخ.");
        }

        var progress = board.Start("نسخ", bytes, files, cancellationToken);
        var createdFiles = new List<string>();
        var createdDirectories = new List<string>();
        var skipped = 0;
        var done = 0;
        try
        {
            foreach (var (source, target) in targets)
            {
                CopyTree(source, target, action.Overwrite, progress, createdFiles, createdDirectories, ref skipped);
                done++;
            }
        }
        catch (OperationCanceledException)
        {
            Rollback(createdFiles, createdDirectories);
            return new ComputerOutcome(ComputerStatus.Cancelled, "تم إلغاء النسخ وأُزيل ما نُسخ.");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Rollback(createdFiles, createdDirectories);
            var mapped = FromException(failure, "النسخ");
            return mapped with { Message = mapped.Message + " أُزيل ما نُسخ جزئياً." };
        }
        finally
        {
            progress.Finish();
        }

        var note = skipped > 0 ? $" (تجاوزت {skipped} عنصراً: روابط أو ملفات حساسة)" : string.Empty;
        return new ComputerOutcome(ComputerStatus.Done, "تم النسخ" + note, done, targets.Count, bytes, targets[0].Target);
    }

    private void CopyTree(
        ComputerItem source, string target, bool overwrite, OperationProgress progress, List<string> createdFiles, List<string> createdDirectories, ref int skipped)
    {
        progress.Cancellation.Token.ThrowIfCancellationRequested();
        if (!source.IsDirectory)
        {
            CopyFile(source.Path, target, overwrite, progress, createdFiles);
            progress.ItemDone();
            return;
        }

        if (File.Exists(target))
        {
            throw new IOException("The destination is a file.");
        }

        if (!Directory.Exists(target))
        {
            Directory.CreateDirectory(target);
            createdDirectories.Add(target);
        }

        var pending = new Stack<(string From, string To)>();
        pending.Push((source.Path, target));
        while (pending.Count > 0)
        {
            var (from, to) = pending.Pop();
            foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos("*", TreeWalker.Options))
            {
                progress.Cancellation.Token.ThrowIfCancellationRequested();
                if (TreeWalker.IsLink(entry) || policy.Evaluate(entry.FullName, PathUse.Read) != PathVerdict.Allowed)
                {
                    skipped++;
                    continue;
                }

                var destination = Path.Combine(to, entry.Name);
                if (entry is DirectoryInfo)
                {
                    if (!Directory.Exists(destination))
                    {
                        Directory.CreateDirectory(destination);
                        createdDirectories.Add(destination);
                    }

                    pending.Push((entry.FullName, destination));
                }
                else
                {
                    CopyFile(entry.FullName, destination, overwrite, progress, createdFiles);
                    progress.ItemDone();
                }
            }
        }

        try
        {
            Directory.SetLastWriteTimeUtc(target, new DateTime(source.ModifiedTicks, DateTimeKind.Utc));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            // The folder's own time is cosmetic.
        }
    }

    private static void CopyFile(string from, string to, bool overwrite, OperationProgress progress, List<string> createdFiles)
    {
        var existed = File.Exists(to);
        if (existed && !overwrite)
        {
            throw new IOException("Exists", unchecked((int)0x80070050));
        }

        var temporary = to + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
        try
        {
            using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[BufferBytes];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    progress.Cancellation.Token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    progress.AddBytes(read);
                }
            }

            File.SetLastWriteTimeUtc(temporary, File.GetLastWriteTimeUtc(from));
            File.Move(temporary, to, overwrite: existed);
            if (!existed)
            {
                createdFiles.Add(to);
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static void Rollback(List<string> files, List<string> directories)
    {
        foreach (var file in files)
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // Left; it was created by this operation and is only a leftover copy.
            }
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
                // Not empty or in use: leave it.
            }
        }
    }

    private ComputerOutcome Move(ComputerAction action, CancellationToken cancellationToken)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (Revalidate(action.Sources, cancellationToken) is { } changed)
        {
            return changed;
        }

        var (targets, problem) = PlanTargets(action);
        if (problem is not null)
        {
            return problem;
        }

        var destinationRoot = action.Argument == "as" ? Path.GetDirectoryName(action.Destination)! : action.Destination;
        if (!Directory.Exists(destinationRoot))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "مجلد الوجهة غير موجود.");
        }

        foreach (var (source, target) in targets)
        {
            var exists = File.Exists(target) || Directory.Exists(target);
            if (exists && (!action.Overwrite || source.IsDirectory || Directory.Exists(target)))
            {
                return new ComputerOutcome(ComputerStatus.Conflict, "الملف موجود بالفعل في المكان الجديد. لم أنقل شيئاً.");
            }
        }

        var done = 0;
        long movedBytes = 0;
        foreach (var (source, target) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = platform.Volumes.VolumeOf(source.Path) == platform.Volumes.VolumeOf(destinationRoot)
                ? MoveWithinVolume(source, target, action.Overwrite)
                : MoveAcrossVolumes(source, target, action.Overwrite, cancellationToken);
            if (!outcome.Succeeded)
            {
                return done == 0
                    ? outcome
                    : new ComputerOutcome(ComputerStatus.Partial, $"نقلت {done} من {targets.Count} فقط. {outcome.Message}", done, targets.Count, movedBytes, targets[0].Target);
            }

            done++;
            movedBytes += source.Size;
        }

        return new ComputerOutcome(ComputerStatus.Done, "تم النقل", done, targets.Count, movedBytes, targets[0].Target);
    }

    private static ComputerOutcome MoveWithinVolume(ComputerItem source, string target, bool overwrite)
    {
        if (source.IsDirectory)
        {
            Directory.Move(source.Path, target);
        }
        else
        {
            File.Move(source.Path, target, overwrite);
        }

        return new ComputerOutcome(ComputerStatus.Done, "تم النقل", 1, 1, source.Size, target);
    }

    /// <summary>Copy, verify, then delete the source: the source is never touched until the destination is established.</summary>
    private ComputerOutcome MoveAcrossVolumes(ComputerItem source, string target, bool overwrite, CancellationToken cancellationToken)
    {
        var progress = board.Start("نقل", source.Size, source.Count, cancellationToken);
        var createdFiles = new List<string>();
        var createdDirectories = new List<string>();
        var skipped = 0;
        try
        {
            var free = platform.Volumes.FreeBytes(Path.GetDirectoryName(target)!);
            if (free is { } available && source.Size + SpaceMarginBytes > available)
            {
                return new ComputerOutcome(ComputerStatus.NoSpace, "المساحة غير كافية لإكمال النقل.");
            }

            try
            {
                CopyTree(source, target, overwrite, progress, createdFiles, createdDirectories, ref skipped);
            }
            catch (OperationCanceledException)
            {
                Rollback(createdFiles, createdDirectories);
                return new ComputerOutcome(ComputerStatus.Cancelled, "تم إلغاء النقل. الأصل لم يُمس.");
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Rollback(createdFiles, createdDirectories);
                var mapped = FromException(failure, "النقل");
                return mapped with { Message = mapped.Message + " الأصل لم يُمس." };
            }

            // Verified completion before anything is deleted: same shape and size, and the source did not change meanwhile.
            var copied = Fingerprint(target, cancellationToken);
            var current = Fingerprint(source.Path, cancellationToken);
            var verified = copied is not null && current is not null && skipped == 0
                && copied.Size == source.Size && copied.Count == source.Count
                && current.Size == source.Size && current.Count == source.Count && current.ModifiedTicks == source.ModifiedTicks;
            if (!verified)
            {
                return new ComputerOutcome(
                    ComputerStatus.Partial,
                    "نسخت الملفات إلى الوجهة لكن لم أحذف الأصل لأني لم أتمكن من التحقق التام (تغيّر الأصل أو تجاوزت عناصر). الأصل باقٍ في مكانه.",
                    0, 1, source.Size, target);
            }

            try
            {
                if (source.IsDirectory)
                {
                    Directory.Delete(source.Path, recursive: true);
                }
                else
                {
                    File.Delete(source.Path);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                return new ComputerOutcome(ComputerStatus.Partial, "نسخت الملفات إلى الوجهة لكن ما قدرتش أحذف الأصل (مستخدم أو مقفول). الأصل باقٍ.", 0, 1, source.Size, target);
            }

            return new ComputerOutcome(ComputerStatus.Done, "تم النقل", 1, 1, source.Size, target);
        }
        finally
        {
            progress.Finish();
        }
    }

    // ------------------------------------------------------------------ rename

    private ComputerOutcome Rename(ComputerAction action)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (Revalidate(action.Sources, CancellationToken.None) is { } changed)
        {
            return changed;
        }

        var source = action.Sources[0];
        var target = action.Destination;
        if (!string.Equals(Path.GetDirectoryName(source.Path), Path.GetDirectoryName(target), StringComparison.OrdinalIgnoreCase))
        {
            return new ComputerOutcome(ComputerStatus.Refused, "إعادة التسمية لا تنقل الملف إلى مكان آخر.");
        }

        var caseOnly = string.Equals(source.Path, target, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && (File.Exists(target) || Directory.Exists(target)))
        {
            return new ComputerOutcome(ComputerStatus.Conflict, "الاسم الجديد مستخدم بالفعل في هذا المجلد.");
        }

        if (source.IsDirectory)
        {
            if (caseOnly)
            {
                var hop = source.Path + "." + Guid.NewGuid().ToString("N")[..6] + ".rename";
                Directory.Move(source.Path, hop);
                Directory.Move(hop, target);
            }
            else
            {
                Directory.Move(source.Path, target);
            }
        }
        else
        {
            File.Move(source.Path, target);
        }

        return new ComputerOutcome(ComputerStatus.Done, "تم تغيير الاسم", 1, 1, source.Size, target);
    }

    // ------------------------------------------------------------------ delete, recycle, restore

    private ComputerOutcome Recycle(ComputerAction action)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (Revalidate(action.Sources, CancellationToken.None) is { } changed)
        {
            return changed;
        }

        // Nothing goes to the bin unless every item can really be recycled: a stronger delete is a separate, explicit request.
        foreach (var item in action.Sources)
        {
            if (!platform.RecycleBin.CanRecycle(item.Path, item.Size))
            {
                return new ComputerOutcome(
                    ComputerStatus.Refused,
                    $"\"{item.Name}\" لا يمكن إرساله إلى سلة المحذوفات (كبير جداً أو على قرص بدون سلة). لم أحذف شيئاً. لو تبي حذفه نهائياً قل «احذفه نهائياً».");
            }
        }

        var done = 0;
        foreach (var item in action.Sources)
        {
            var result = platform.RecycleBin.Recycle(item.Path);
            var gone = !File.Exists(item.Path) && !Directory.Exists(item.Path);
            if (result != RecycleResult.Done || !gone)
            {
                var why = result == RecycleResult.InUse ? "مستخدم من برنامج آخر" : "رفضه Windows";
                return done == 0
                    ? new ComputerOutcome(ComputerStatus.Failed, $"ما قدرتش أنقل \"{item.Name}\" إلى السلة ({why}). لم يتغير شيء.")
                    : new ComputerOutcome(ComputerStatus.Partial, $"نقلت {done} من {action.Sources.Count} إلى السلة. \"{item.Name}\" ({why}) وما بعده بقي.", done, action.Sources.Count);
            }

            ledger.Recycled(item.Path);
            done++;
        }

        return new ComputerOutcome(ComputerStatus.Done, "تم النقل إلى سلة المحذوفات", done, action.Sources.Count, action.TotalBytes);
    }

    private ComputerOutcome DeletePermanent(ComputerAction action)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (Revalidate(action.Sources, CancellationToken.None) is { } changed)
        {
            return changed;
        }

        var done = 0;
        foreach (var item in action.Sources)
        {
            try
            {
                if (item.IsDirectory)
                {
                    Directory.Delete(item.Path, recursive: true);
                }
                else
                {
                    File.Delete(item.Path);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                var mapped = FromException(failure, "الحذف");
                return done == 0
                    ? mapped
                    : new ComputerOutcome(ComputerStatus.Partial, $"حذفت {done} من {action.Sources.Count} فقط. {mapped.Message}", done, action.Sources.Count);
            }

            done++;
        }

        return new ComputerOutcome(ComputerStatus.Done, "تم الحذف نهائياً", done, action.Sources.Count, action.TotalBytes);
    }

    private ComputerOutcome Restore(ComputerAction action)
    {
        var original = action.Argument;
        var verdict = policy.Evaluate(original, PathUse.Mutate);
        if (verdict != PathVerdict.Allowed)
        {
            return new ComputerOutcome(ComputerStatus.Refused, PathPolicy.Reason(verdict));
        }

        if (action.OwnItem && !ledger.IsRecycled(original))
        {
            return new ComputerOutcome(ComputerStatus.Refused, "لا أتذكر أني أنا من حذف هذا العنصر. يحتاج موافقتك.");
        }

        var item = platform.RecycleBin.List(2000)
            .Where(i => string.Equals(i.OriginalPath, original, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.DeletedAt)
            .FirstOrDefault();
        if (item is null)
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "ما لقيت هذا العنصر في سلة المحذوفات.");
        }

        if (File.Exists(original) || Directory.Exists(original))
        {
            return new ComputerOutcome(ComputerStatus.Conflict, "يوجد ملف بنفس الاسم في مكانه الأصلي. لم أستعد شيئاً.");
        }

        if (Path.GetDirectoryName(original) is not { } parent || !Directory.Exists(parent))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "المجلد الأصلي لهذا العنصر لم يعد موجوداً.");
        }

        if (!platform.RecycleBin.Restore(item, original))
        {
            return new ComputerOutcome(ComputerStatus.Failed, "ما قدرتش أستعيد العنصر من السلة.");
        }

        ledger.Restored(original);
        return new ComputerOutcome(ComputerStatus.Done, "تمت الاستعادة", 1, 1, item.Size, original);
    }

    private ComputerOutcome EmptyBin() =>
        platform.RecycleBin.Empty()
            ? new ComputerOutcome(ComputerStatus.Done, "تم تفريغ سلة المحذوفات")
            : new ComputerOutcome(ComputerStatus.Failed, "ما قدرتش أفرّغ السلة.");

    // ------------------------------------------------------------------ archives

    private ComputerOutcome CreateArchive(ComputerAction action, CancellationToken cancellationToken)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (Revalidate(action.Sources, cancellationToken) is { } changed)
        {
            return changed;
        }

        if (action.Sources.Any(s => PathPolicy.IsUnder(action.Destination, s.Path)))
        {
            return new ComputerOutcome(ComputerStatus.Refused, "لا يمكن وضع ملف ZIP داخل المجلد الذي يضغطه.");
        }

        var directory = Path.GetDirectoryName(action.Destination)!;
        if (!Directory.Exists(directory))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "مجلد الوجهة غير موجود.");
        }

        if (platform.Volumes.FreeBytes(directory) is { } free && action.TotalBytes + SpaceMarginBytes > free)
        {
            return new ComputerOutcome(ComputerStatus.NoSpace, "المساحة غير كافية لإنشاء ملف ZIP.");
        }

        var progress = board.Start("ضغط", action.TotalBytes, action.TotalCount, cancellationToken);
        try
        {
            return archives.Create([.. action.Sources.Select(s => s.Path)], action.Destination, progress, progress.Cancellation.Token);
        }
        finally
        {
            progress.Finish();
        }
    }

    private ComputerOutcome ExtractArchive(ComputerAction action, CancellationToken cancellationToken)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        if (Revalidate(action.Sources, cancellationToken) is { } changed)
        {
            return changed;
        }

        var probe = Directory.Exists(action.Destination) ? action.Destination : Path.GetDirectoryName(action.Destination)!;
        var free = platform.Volumes.FreeBytes(probe) ?? long.MaxValue;
        var progress = board.Start("فك الضغط", action.Sources[0].Size, 0, cancellationToken);
        try
        {
            return archives.Extract(action.Sources[0].Path, action.Destination, action.Overwrite, free, progress, progress.Cancellation.Token);
        }
        finally
        {
            progress.Finish();
        }
    }

    // ------------------------------------------------------------------ open, screenshot, send

    private ComputerOutcome Open(ComputerAction action, ComputerExecutionContext context)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        var path = action.Sources[0].Path;
        if (action.Operation is ComputerOperation.OpenItem or ComputerOperation.OpenWith && File.Exists(path) && PathPolicy.IsExecutable(path))
        {
            return new ComputerOutcome(ComputerStatus.Refused, "هذا النوع من الملفات لا أشغله مباشرة لأسباب أمان.");
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "ما لقيت الملف أو المجلد.");
        }

        bool opened;
        switch (action.Operation)
        {
            case ComputerOperation.OpenFolder:
                opened = platform.Shell.OpenFolder(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!);
                break;
            case ComputerOperation.RevealItem:
                opened = platform.Shell.Reveal(path);
                break;
            case ComputerOperation.OpenWith:
                if (context.Catalog?.ById(action.Argument) is not { Restricted: false } application)
                {
                    return new ComputerOutcome(ComputerStatus.Refused, "هذا التطبيق غير متاح لفتح الملفات.");
                }

                opened = platform.Shell.OpenWith(application.LaunchTarget, path);
                break;
            default:
                opened = Directory.Exists(path) ? platform.Shell.OpenFolder(path) : platform.Shell.OpenItem(path);
                break;
        }

        return opened
            ? new ComputerOutcome(ComputerStatus.Done, "تم الفتح", 1, 1, 0, path)
            : new ComputerOutcome(ComputerStatus.Failed, "ما قدرتش أفتحه.");
    }

    private ComputerOutcome Screenshot(ComputerAction action, ComputerExecutionContext context)
    {
        var directory = Path.GetDirectoryName(action.Destination)!;
        Directory.CreateDirectory(directory);
        CaptureResult captured;
        if (action.Argument == "desktop")
        {
            captured = platform.Capture.CaptureScreen(action.Destination);
        }
        else
        {
            if (context.WindowHandleOf(action.Argument) is not { } handle)
            {
                return new ComputerOutcome(ComputerStatus.NotFound, "ما لقيت هذه النافذة.");
            }

            captured = platform.Capture.CaptureWindow(handle, action.Destination);
        }

        return captured.Done
            ? new ComputerOutcome(ComputerStatus.Done, $"تم التقاط الصورة ({captured.Width}×{captured.Height})", 1, 1, new FileInfo(action.Destination).Length, action.Destination)
            : new ComputerOutcome(ComputerStatus.Failed, captured.Problem ?? "ما قدرتش ألتقط الصورة الآن.");
    }

    private ComputerOutcome Send(ComputerAction action, ComputerExecutionContext context, CancellationToken cancellationToken)
    {
        if (CheckPaths(action) is { } refused)
        {
            return refused;
        }

        var path = action.Sources[0].Path;
        if (context.Delivery is not { CanDeliver: true } delivery)
        {
            return new ComputerOutcome(ComputerStatus.Refused, "هذه القناة لا تستقبل الملفات.");
        }

        if (!File.Exists(path))
        {
            return new ComputerOutcome(ComputerStatus.NotFound, "ما لقيت الملف.");
        }

        var length = new FileInfo(path).Length;
        if (length > delivery.MaxFileBytes)
        {
            return new ComputerOutcome(ComputerStatus.Refused, $"الملف كبير جداً للإرسال ({Format.Bytes(length)}). الحد الأقصى {Format.Bytes(delivery.MaxFileBytes)}.");
        }

        if (Revalidate(action.Sources, cancellationToken) is { } changed)
        {
            return changed;
        }

        try
        {
            return delivery.SendFileAsync(path, Path.GetFileName(path), cancellationToken).GetAwaiter().GetResult()
                ? new ComputerOutcome(ComputerStatus.Done, "تم إرسال الملف", 1, 1, length, path)
                : new ComputerOutcome(ComputerStatus.Failed, "ما قدرتش أرسل الملف.");
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // A transfer that failed half way may or may not have reached the owner: that is an unknown outcome, never a plain failure.
            return new ComputerOutcome(ComputerStatus.Unknown, "قد يكون الملف أُرسل أو لا؛ لم أستطع التأكد.");
        }
    }
}
