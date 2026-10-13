using System.Collections.Concurrent;
using Jarvis.Brain;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Desktop;

namespace Jarvis.Infrastructure.Computer;

/// <summary>The names of the computer-control tools. A closed list: the model cannot invent one.</summary>
public static class ComputerToolNames
{
    public const string List = "fs_list";
    public const string Info = "fs_info";
    public const string Search = "fs_search";
    public const string ReadText = "fs_read_text";
    public const string Storage = "storage_report";
    public const string RecycleBin = "recycle_bin";
    public const string ArchiveList = "archive_list";
    public const string TopProcesses = "top_processes";
    public const string Operations = "file_operations";
    public const string CreateFolder = "fs_create_folder";
    public const string WriteText = "fs_write_text";
    public const string Copy = "fs_copy";
    public const string Move = "fs_move";
    public const string Rename = "fs_rename";
    public const string Delete = "fs_delete";
    public const string RestoreRecycled = "recycle_restore";
    public const string EmptyRecycleBin = "recycle_empty";
    public const string ArchiveCreate = "archive_create";
    public const string ArchiveExtract = "archive_extract";
    public const string Open = "fs_open";
    public const string Screenshot = "take_screenshot";
    public const string SendFile = "send_file";
}

public sealed record BuildResult(ComputerAction? Action, string? Error)
{
    public static BuildResult Fail(string message) => new(null, message);

    public static BuildResult Ok(ComputerAction action) => new(action, null);
}

/// <summary>
/// Computer control as one coherent surface: the owner's folders and aliases, the path policy, opaque handles for follow-ups, path-aware
/// locks, progress, and the builder that turns a validated tool call into one typed, fully resolved <see cref="ComputerAction"/>.
/// The model supplies names and intent; this class and the policy decide what concrete paths are touched, and nothing here runs a
/// program, a script or a command.
/// </summary>
public sealed class ComputerControl
{
    private static readonly Lazy<ComputerControl> DefaultInstance = new(() =>
    {
        var data = Runtime.LocalRuntime.DefaultDataDirectory(System.Environment.GetEnvironmentVariable);
        return new ComputerControl(ComputerEnvironment.ForWindows(data), WindowsComputerPlatform.Create());
    });

    private readonly ConcurrentDictionary<string, string> _approvedSnapshots = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _snapshotOrder = new();

    public ComputerControl(ComputerEnvironment environment, ComputerPlatform platform, TimeProvider? time = null)
    {
        Environment = environment;
        Platform = platform;
        Time = time ?? TimeProvider.System;
        Policy = new PathPolicy(environment);
        Handles = new FileHandles(Time);
        Resolver = new PathResolver(environment, Policy, Handles);
        Locks = new PathLocks();
        Progress = new ProgressBoard();
        Results = new ComputerResults();
        Ledger = new OwnWorkLedger();
        Archives = new ArchiveOperations(Policy);
        Operations = new FileOperations(Policy, platform, Progress, Ledger, Archives);
        Reads = new ComputerReads(environment, Policy, Handles, Time);
        Storage = new StorageAnalysis(Policy);
    }

    public static ComputerControl Default => DefaultInstance.Value;

    /// <summary>The real Windows computer module with <paramref name="dataDirectory"/> kept private. The standard data directory gives the shared default instance.</summary>
    public static ComputerControl ForDataDirectory(string dataDirectory)
    {
        var data = Path.GetFullPath(dataDirectory);
        var standard = Path.GetFullPath(Runtime.LocalRuntime.DefaultDataDirectory(System.Environment.GetEnvironmentVariable));
        return string.Equals(data.TrimEnd('\\'), standard.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            ? Default
            : new ComputerControl(ComputerEnvironment.ForWindows(data), WindowsComputerPlatform.Create());
    }

    public ComputerEnvironment Environment { get; }

    public ComputerPlatform Platform { get; }

    public TimeProvider Time { get; }

    public PathPolicy Policy { get; }

    public FileHandles Handles { get; }

    public PathResolver Resolver { get; }

    public PathLocks Locks { get; }

    public ProgressBoard Progress { get; }

    public ComputerResults Results { get; }

    public OwnWorkLedger Ledger { get; }

    public ArchiveOperations Archives { get; }

    public FileOperations Operations { get; }

    public ComputerReads Reads { get; }

    public StorageAnalysis Storage { get; }

    private readonly ConcurrentQueue<string> _diagnostics = new();

    /// <summary>Sanitized internal diagnostics (no file names, no content): what the module itself refused to trust. Bounded.</summary>
    public IReadOnlyList<string> Diagnostics => [.. _diagnostics];

    public void Diagnose(string message)
    {
        _diagnostics.Enqueue(message);
        while (_diagnostics.Count > 100 && _diagnostics.TryDequeue(out _))
        {
        }
    }

    /// <summary>Where files and screenshots go back to the owner. Set by the transport (Telegram); absent in the local console.</summary>
    public IOwnerDelivery? Delivery { get; set; }

    // ------------------------------------------------------------------ approval snapshots

    /// <summary>
    /// Remembers the exact action an approval prompt showed. The call that runs after the owner's tap must still be exactly that action
    /// (same items in the same state); otherwise it is refused and the owner is asked again.
    /// </summary>
    public void RememberApproved(string fingerprint, string canonical)
    {
        _approvedSnapshots[fingerprint] = canonical;
        _snapshotOrder.Enqueue(fingerprint);
        while (_snapshotOrder.Count > 400 && _snapshotOrder.TryDequeue(out var old))
        {
            _approvedSnapshots.TryRemove(old, out _);
        }
    }

    public bool MatchesApproved(string? fingerprint, string canonical) =>
        fingerprint is not null && _approvedSnapshots.TryGetValue(fingerprint, out var shown) && string.Equals(shown, canonical, StringComparison.Ordinal);

    // ------------------------------------------------------------------ building actions from tool calls

    public static bool IsComputerTool(string toolName) => toolName is
        ComputerToolNames.CreateFolder or ComputerToolNames.WriteText or ComputerToolNames.Copy or ComputerToolNames.Move
        or ComputerToolNames.Rename or ComputerToolNames.Delete or ComputerToolNames.RestoreRecycled or ComputerToolNames.EmptyRecycleBin
        or ComputerToolNames.ArchiveCreate or ComputerToolNames.ArchiveExtract or ComputerToolNames.Open
        or ComputerToolNames.Screenshot or ComputerToolNames.SendFile;

    public BuildResult Build(string toolName, ToolArguments args, IApplicationCatalog? catalog = null, DesktopControl? desktop = null)
    {
        try
        {
            return toolName switch
            {
                ComputerToolNames.CreateFolder => BuildCreateFolder(args),
                ComputerToolNames.WriteText => BuildWriteText(args),
                ComputerToolNames.Copy => BuildCopyOrMove(ComputerOperation.Copy, args),
                ComputerToolNames.Move => BuildCopyOrMove(ComputerOperation.Move, args),
                ComputerToolNames.Rename => BuildRename(args),
                ComputerToolNames.Delete => BuildDelete(args),
                ComputerToolNames.RestoreRecycled => BuildRestore(args),
                ComputerToolNames.EmptyRecycleBin => BuildResult.Ok(new ComputerAction(ComputerOperation.EmptyRecycleBin)),
                ComputerToolNames.ArchiveCreate => BuildArchiveCreate(args),
                ComputerToolNames.ArchiveExtract => BuildArchiveExtract(args),
                ComputerToolNames.Open => BuildOpen(args, catalog),
                ComputerToolNames.Screenshot => BuildScreenshot(args, desktop),
                ComputerToolNames.SendFile => BuildSend(args),
                _ => BuildResult.Fail("أداة غير معروفة."),
            };
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return BuildResult.Fail("ما قدرتش أقرأ هذا المكان بسبب صلاحيات Windows.");
        }
    }

    private (string? Path, string? Error) One(string? raw, PathUse use, bool mustExist)
    {
        switch (Resolver.Resolve(raw, use, mustExist))
        {
            case PathResolution.Found found:
                return (found.Path, null);
            case PathResolution.Ambiguous ambiguous:
                return (null, DescribeAmbiguity(ambiguous));
            case PathResolution.NotFound notFound:
                return (null, notFound.Message);
            case PathResolution.Refused refused:
                return (null, refused.Message);
            default:
                return (null, "مسار غير صالح.");
        }
    }

    private string DescribeAmbiguity(PathResolution.Ambiguous ambiguous) =>
        ambiguous.Message + " " + string.Join(" | ", ambiguous.Candidates.Take(6).Select(c => $"{Handles.Issue(c)} = {c}"))
        + " (استخدم المعرّف f-... أو المسار الكامل).";

    /// <summary>Resolves a ';'-separated list of names, handles or paths to existing, distinct, non-nested items.</summary>
    public (List<string>? Paths, string? Error) Many(string? raw, PathUse use)
    {
        var tokens = (raw ?? string.Empty).Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return (null, "لم يُحدد أي ملف أو مجلد.");
        }

        if (tokens.Length > ComputerAction.MaxItems)
        {
            return (null, $"العدد كبير ({tokens.Length}). حدد أقل من {ComputerAction.MaxItems} عنصر.");
        }

        var paths = new List<string>();
        foreach (var token in tokens)
        {
            var (path, error) = One(token, use, true);
            if (path is null)
            {
                return (null, error);
            }

            paths.Add(path);
        }

        paths = [.. paths.Distinct(StringComparer.OrdinalIgnoreCase)];
        paths = [.. paths.Where(p => !paths.Any(other => !string.Equals(other, p, StringComparison.OrdinalIgnoreCase) && PathPolicy.IsUnder(p, other)))];
        return (paths, null);
    }

    private (List<ComputerItem>? Items, string? Error) Items(IEnumerable<string> paths, bool refuseLinks = true)
    {
        var items = new List<ComputerItem>();
        foreach (var path in paths)
        {
            if (refuseLinks && PathPolicy.IsLink(path))
            {
                return (null, $"\"{Path.GetFileName(path)}\" رابط (shortcut/junction)، ولا أتعامل معه.");
            }

            if (Policy.HasLinkAncestor(path))
            {
                return (null, "المسار يمر عبر رابط (junction)، ولا أتعامل معه.");
            }

            var item = FileOperations.Fingerprint(path);
            if (item is null)
            {
                return (null, $"ما لقيت \"{Path.GetFileName(path)}\".");
            }

            items.Add(item);
        }

        return (items, null);
    }

    private static bool Flag(ToolArguments args, string name) => args.GetString(name)?.Trim().ToLowerInvariant() is "yes" or "true" or "1" or "نعم";

    private BuildResult BuildCreateFolder(ToolArguments args)
    {
        var (path, error) = One(args.GetString("path"), PathUse.Write, false);
        if (path is null)
        {
            return BuildResult.Fail(error!);
        }

        if (File.Exists(path) || Directory.Exists(path))
        {
            return BuildResult.Fail("المجلد أو الملف موجود بالفعل.");
        }

        if (Path.GetDirectoryName(path) is not { } parent || !Directory.Exists(parent))
        {
            return BuildResult.Fail("المجلد الذي تريد الإنشاء فيه غير موجود.");
        }

        return BuildResult.Ok(new ComputerAction(ComputerOperation.CreateFolder) { Destination = path });
    }

    private BuildResult BuildWriteText(ToolArguments args)
    {
        var mode = args.GetString("mode")?.Trim().ToLowerInvariant();
        mode = string.IsNullOrEmpty(mode) ? "create" : mode;
        if (mode is not ("create" or "append" or "replace"))
        {
            return BuildResult.Fail("mode يجب أن يكون create أو append أو replace.");
        }

        var text = args.GetString("text") ?? string.Empty;
        if (text.Length > ComputerAction.MaxTextCharacters)
        {
            return BuildResult.Fail($"النص أطول من الحد ({ComputerAction.MaxTextCharacters} حرف).");
        }

        var (path, error) = One(args.GetString("path"), mode == "create" ? PathUse.Write : PathUse.Mutate, mode != "create");
        if (path is null)
        {
            return BuildResult.Fail(error!);
        }

        if (PathPolicy.IsExecutable(path))
        {
            return BuildResult.Fail("لا أنشئ أو أعدّل ملفات تنفيذية أو سكربتات.");
        }

        switch (mode)
        {
            case "create":
                if (File.Exists(path) || Directory.Exists(path))
                {
                    return BuildResult.Fail("الملف موجود بالفعل. لم أستبدله؛ استخدم mode=append للإضافة أو replace للاستبدال بموافقتك.");
                }

                if (Path.GetDirectoryName(path) is not { } parent || !Directory.Exists(parent))
                {
                    return BuildResult.Fail("المجلد الذي تريد الإنشاء فيه غير موجود.");
                }

                return BuildResult.Ok(new ComputerAction(ComputerOperation.WriteText) { Destination = path, Text = text });
            case "append":
                return File.Exists(path)
                    ? BuildResult.Ok(new ComputerAction(ComputerOperation.AppendText) { Destination = path, Text = text })
                    : BuildResult.Fail("الملف غير موجود.");
            default:
                if (!File.Exists(path))
                {
                    return BuildResult.Fail("الملف غير موجود.");
                }

                var (items, itemError) = Items([path]);
                return items is null
                    ? BuildResult.Fail(itemError!)
                    : BuildResult.Ok(new ComputerAction(ComputerOperation.ReplaceText)
                    {
                        Destination = path,
                        Text = text,
                        Sources = items,
                        ScratchFile = Ledger.IsCreated(path),
                    });
        }
    }

    private BuildResult BuildCopyOrMove(ComputerOperation operation, ToolArguments args)
    {
        var move = operation == ComputerOperation.Move;
        var (paths, error) = Many(args.GetString("source"), move ? PathUse.Mutate : PathUse.Read);
        if (paths is null)
        {
            return BuildResult.Fail(error!);
        }

        var (items, itemError) = Items(paths);
        if (items is null)
        {
            return BuildResult.Fail(itemError!);
        }

        var (destination, destinationError) = One(args.GetString("destination"), PathUse.Write, false);
        if (destination is null)
        {
            return BuildResult.Fail(destinationError!);
        }

        var intoFolder = Directory.Exists(destination);
        if (!intoFolder)
        {
            if (items.Count > 1)
            {
                return BuildResult.Fail("لعدة عناصر لازم تكون الوجهة مجلداً موجوداً.");
            }

            if (Path.GetDirectoryName(destination) is not { } parent || !Directory.Exists(parent))
            {
                return BuildResult.Fail("مجلد الوجهة غير موجود.");
            }
        }

        foreach (var item in items)
        {
            if (item.IsDirectory && PathPolicy.IsUnder(intoFolder ? destination : Path.GetDirectoryName(destination)!, item.Path))
            {
                return BuildResult.Fail("لا يمكن وضع مجلد داخل نفسه.");
            }
        }

        var targets = items.Select(i => intoFolder ? Path.Combine(destination, i.Name) : destination).ToList();
        if (move && intoFolder && items.Any(i => string.Equals(Path.GetDirectoryName(i.Path), destination, StringComparison.OrdinalIgnoreCase)))
        {
            return BuildResult.Fail("العنصر موجود بالفعل في هذا المجلد.");
        }

        var existing = targets.Where(t => File.Exists(t) || Directory.Exists(t)).ToList();
        var conflict = args.GetString("conflict")?.Trim().ToLowerInvariant();
        var argument = intoFolder ? "into" : "as";
        var overwrite = false;
        var final = destination;
        if (existing.Count > 0)
        {
            switch (conflict)
            {
                case "replace":
                    overwrite = true;
                    break;
                case "keep_both":
                    if (intoFolder)
                    {
                        argument = "into-keep";
                    }
                    else
                    {
                        final = FileOperations.UniqueName(Path.GetDirectoryName(destination)!, Path.GetFileName(destination));
                    }

                    break;
                default:
                    var names = string.Join(", ", existing.Take(5).Select(e => "\"" + Path.GetFileName(e) + "\""));
                    return BuildResult.Fail(
                        $"الملف موجود بالفعل في المكان الجديد: {names}. اسأل المالك: استبدال (conflict=replace) أم الاحتفاظ بالاثنين (conflict=keep_both) أم إلغاء؟");
            }
        }

        return BuildResult.Ok(new ComputerAction(operation)
        {
            Sources = items,
            Destination = final,
            Argument = argument,
            Overwrite = overwrite,
        });
    }

    private BuildResult BuildRename(ToolArguments args)
    {
        var (path, error) = One(args.GetString("path"), PathUse.Mutate, true);
        if (path is null)
        {
            return BuildResult.Fail(error!);
        }

        var newName = args.GetString("new_name")?.Trim() ?? string.Empty;
        if (newName.Length == 0 || newName.Length > 200 || newName is "." or ".."
            || newName.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 || newName.Any(char.IsControl)
            || newName.EndsWith('.') || newName.EndsWith(' '))
        {
            return BuildResult.Fail("الاسم الجديد غير صالح.");
        }

        var isFile = File.Exists(path);
        if (isFile)
        {
            var old = Path.GetExtension(path);
            var given = Path.GetExtension(newName);
            var explicitExtension = given.Length is > 1 and <= 8 && given[1..].All(char.IsAsciiLetterOrDigit) && !given[1..].All(char.IsAsciiDigit);
            if (!explicitExtension && old.Length > 0)
            {
                newName += old;
            }
        }

        var directory = Path.GetDirectoryName(path)!;
        var destination = Path.Combine(directory, newName);
        if (string.Equals(path, destination, StringComparison.Ordinal))
        {
            return BuildResult.Fail("الاسم الجديد هو نفس الاسم الحالي.");
        }

        if (!string.Equals(path, destination, StringComparison.OrdinalIgnoreCase) && (File.Exists(destination) || Directory.Exists(destination)))
        {
            return BuildResult.Fail("الاسم الجديد مستخدم بالفعل في هذا المجلد.");
        }

        if (PathPolicy.Normalize(destination, out var nameError) is null)
        {
            return BuildResult.Fail(nameError);
        }

        var (items, itemError) = Items([path]);
        return items is null
            ? BuildResult.Fail(itemError!)
            : BuildResult.Ok(new ComputerAction(ComputerOperation.Rename) { Sources = items, Destination = destination });
    }

    private BuildResult BuildDelete(ToolArguments args)
    {
        var (paths, error) = Many(args.GetString("path"), PathUse.Mutate);
        if (paths is null)
        {
            return BuildResult.Fail(error!);
        }

        var (items, itemError) = Items(paths);
        if (items is null)
        {
            return BuildResult.Fail(itemError!);
        }

        return BuildResult.Ok(new ComputerAction(Flag(args, "permanent") ? ComputerOperation.DeletePermanent : ComputerOperation.Recycle) { Sources = items });
    }

    private BuildResult BuildRestore(ToolArguments args)
    {
        var wanted = args.GetString("item")?.Trim() ?? string.Empty;
        if (wanted.Length == 0)
        {
            return BuildResult.Fail("لم يُحدد العنصر.");
        }

        var all = Platform.RecycleBin.List(2000);
        var byPath = all.Where(i => string.Equals(i.OriginalPath, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        var matches = byPath.Count > 0
            ? byPath
            : [.. all.Where(i => string.Equals(Path.GetFileName(i.OriginalPath), wanted, StringComparison.OrdinalIgnoreCase))];
        if (matches.Count == 0)
        {
            return BuildResult.Fail("ما لقيت هذا العنصر في سلة المحذوفات.");
        }

        var distinct = matches.Select(m => m.OriginalPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count > 1)
        {
            return BuildResult.Fail("أكثر من عنصر بهذا الاسم في السلة: " + string.Join(" | ", distinct.Take(5)) + ". حدد المسار الأصلي.");
        }

        var original = distinct[0];
        var verdict = Policy.Evaluate(original, PathUse.Mutate);
        if (verdict != PathVerdict.Allowed)
        {
            return BuildResult.Fail(PathPolicy.Reason(verdict));
        }

        if (File.Exists(original) || Directory.Exists(original))
        {
            return BuildResult.Fail("يوجد ملف بنفس الاسم في مكانه الأصلي. لم أستعد شيئاً.");
        }

        return BuildResult.Ok(new ComputerAction(ComputerOperation.RestoreRecycled)
        {
            Argument = original,
            OwnItem = Ledger.IsRecycled(original),
        });
    }

    private BuildResult BuildArchiveCreate(ToolArguments args)
    {
        var (paths, error) = Many(args.GetString("source"), PathUse.Read);
        if (paths is null)
        {
            return BuildResult.Fail(error!);
        }

        var (items, itemError) = Items(paths);
        if (items is null)
        {
            return BuildResult.Fail(itemError!);
        }

        var first = items[0];
        var parent = Path.GetDirectoryName(first.Path.TrimEnd('\\'))!;
        string target;
        var requested = args.GetString("destination");
        if (string.IsNullOrWhiteSpace(requested))
        {
            target = Path.Combine(parent, (items.Count == 1 ? first.Name : "Archive") + ".zip");
        }
        else
        {
            var (resolved, resolveError) = One(requested, PathUse.Write, false);
            if (resolved is null)
            {
                return BuildResult.Fail(resolveError!);
            }

            target = Directory.Exists(resolved)
                ? Path.Combine(resolved, (items.Count == 1 ? Path.GetFileNameWithoutExtension(first.Name) : "Archive") + ".zip")
                : resolved.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? resolved : resolved + ".zip";
        }

        if (File.Exists(target) || Directory.Exists(target))
        {
            return BuildResult.Fail("ملف ZIP بهذا الاسم موجود بالفعل. اختر اسماً آخر.");
        }

        if (Path.GetDirectoryName(target) is not { } directory || !Directory.Exists(directory))
        {
            return BuildResult.Fail("مجلد الوجهة غير موجود.");
        }

        var verdict = Policy.Evaluate(target, PathUse.Write);
        if (verdict != PathVerdict.Allowed)
        {
            return BuildResult.Fail(PathPolicy.Reason(verdict));
        }

        if (items.Any(i => PathPolicy.IsUnder(target, i.Path)))
        {
            return BuildResult.Fail("لا يمكن وضع ملف ZIP داخل المجلد الذي يضغطه.");
        }

        return BuildResult.Ok(new ComputerAction(ComputerOperation.ArchiveCreate) { Sources = items, Destination = target });
    }

    private BuildResult BuildArchiveExtract(ToolArguments args)
    {
        var (archive, error) = One(args.GetString("archive"), PathUse.Read, true);
        if (archive is null)
        {
            return BuildResult.Fail(error!);
        }

        if (!File.Exists(archive) || !archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return BuildResult.Fail("هذا ليس ملف ZIP. أدعم ZIP فقط.");
        }

        string destination;
        var requested = args.GetString("destination");
        if (string.IsNullOrWhiteSpace(requested))
        {
            destination = Path.Combine(Path.GetDirectoryName(archive)!, Path.GetFileNameWithoutExtension(archive));
        }
        else
        {
            var (resolved, resolveError) = One(requested, PathUse.Write, false);
            if (resolved is null)
            {
                return BuildResult.Fail(resolveError!);
            }

            destination = resolved;
        }

        if (File.Exists(destination))
        {
            return BuildResult.Fail("الوجهة ملف وليست مجلداً.");
        }

        var verdict = Policy.Evaluate(destination, PathUse.Write);
        if (verdict != PathVerdict.Allowed)
        {
            return BuildResult.Fail(PathPolicy.Reason(verdict));
        }

        if (!Directory.Exists(destination) && (Path.GetDirectoryName(destination) is not { } parent || !Directory.Exists(parent)))
        {
            return BuildResult.Fail("مجلد الوجهة غير موجود.");
        }

        var (items, itemError) = Items([archive]);
        return items is null
            ? BuildResult.Fail(itemError!)
            : BuildResult.Ok(new ComputerAction(ComputerOperation.ArchiveExtract)
            {
                Sources = items,
                Destination = destination,
                Overwrite = Flag(args, "overwrite"),
            });
    }

    private BuildResult BuildOpen(ToolArguments args, IApplicationCatalog? catalog)
    {
        var how = args.GetString("how")?.Trim().ToLowerInvariant();
        how = string.IsNullOrEmpty(how) ? "open" : how;
        if (how is not ("open" or "folder" or "reveal"))
        {
            return BuildResult.Fail("how يجب أن يكون open أو folder أو reveal.");
        }

        var (path, error) = One(args.GetString("path"), how == "open" ? PathUse.Read : PathUse.List, true);
        if (path is null)
        {
            return BuildResult.Fail(error!);
        }

        var (items, itemError) = Items([path], refuseLinks: false);
        if (items is null)
        {
            return BuildResult.Fail(itemError!);
        }

        var item = items[0];
        if (how == "folder")
        {
            var folder = item.IsDirectory ? item : FileOperations.Fingerprint(Path.GetDirectoryName(item.Path)!);
            return folder is null
                ? BuildResult.Fail("ما لقيت المجلد.")
                : BuildResult.Ok(new ComputerAction(ComputerOperation.OpenFolder) { Sources = [folder with { Size = 0, Count = 0 }] });
        }

        if (how == "reveal")
        {
            return BuildResult.Ok(new ComputerAction(ComputerOperation.RevealItem) { Sources = [item with { Size = 0, Count = 0 }] });
        }

        if (item.IsDirectory)
        {
            return BuildResult.Ok(new ComputerAction(ComputerOperation.OpenFolder) { Sources = [item with { Size = 0, Count = 0 }] });
        }

        if (PathPolicy.IsExecutable(path))
        {
            return BuildResult.Fail("هذا النوع من الملفات لا أشغله مباشرة لأسباب أمان. أقدر أفتح مكانه في المجلد.");
        }

        var app = args.GetString("app")?.Trim();
        if (string.IsNullOrEmpty(app))
        {
            return BuildResult.Ok(new ComputerAction(ComputerOperation.OpenItem) { Sources = [item] });
        }

        switch (catalog?.Resolve(app))
        {
            case AppResolution.Unique unique when unique.App.Restricted:
                return BuildResult.Fail("هذا التطبيق أداة نظام ولا أستخدمه لفتح الملفات.");
            case AppResolution.Unique unique:
                return BuildResult.Ok(new ComputerAction(ComputerOperation.OpenWith) { Sources = [item], Argument = unique.App.Id });
            case AppResolution.Ambiguous ambiguous:
                return BuildResult.Fail($"أكثر من تطبيق يطابق \"{app}\": {string.Join(", ", ambiguous.Candidates.Select(c => c.DisplayName))}. أي واحد؟");
            default:
                return BuildResult.Fail($"ما لقيت تطبيق باسم \"{app}\".");
        }
    }

    private BuildResult BuildScreenshot(ToolArguments args, DesktopControl? desktop)
    {
        var target = args.GetString("target")?.Trim();
        var argument = "desktop";
        if (!string.IsNullOrEmpty(target) && !target.Equals("desktop", StringComparison.OrdinalIgnoreCase)
            && !target.Equals("screen", StringComparison.OrdinalIgnoreCase) && target != "الشاشة")
        {
            switch (desktop?.Resolve(target))
            {
                case WindowResolution.Unique unique:
                    argument = unique.Window.Id;
                    break;
                case WindowResolution.AmbiguousWindows many:
                    return BuildResult.Fail("أكثر من نافذة تطابق ذلك: " + string.Join(" | ", many.Windows.Take(5).Select(w => w.Application + " — " + w.Title)) + ". أي واحدة؟");
                default:
                    return BuildResult.Fail($"ما لقيت نافذة \"{target}\" مفتوحة.");
            }
        }

        var name = $"capture-{Time.GetLocalNow():yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}.png";
        var directory = Delivery is { CanDeliver: true } ? Environment.TempDirectory : Environment.ScreenshotDirectory;
        return BuildResult.Ok(new ComputerAction(ComputerOperation.Screenshot) { Argument = argument, Destination = Path.Combine(directory, name) });
    }

    private BuildResult BuildSend(ToolArguments args)
    {
        var (path, error) = One(args.GetString("path"), PathUse.Read, true);
        if (path is null)
        {
            return BuildResult.Fail(error!);
        }

        if (Directory.Exists(path))
        {
            return BuildResult.Fail("لا أرسل مجلدات مباشرة. اطلب ضغطه كملف ZIP أولاً ثم أرسله.");
        }

        if (Delivery is not { CanDeliver: true } delivery)
        {
            return BuildResult.Fail("هذه القناة لا تستقبل الملفات (متاح عبر Telegram).");
        }

        var (items, itemError) = Items([path], refuseLinks: true);
        if (items is null)
        {
            return BuildResult.Fail(itemError!);
        }

        return items[0].Size > delivery.MaxFileBytes
            ? BuildResult.Fail($"الملف كبير جداً للإرسال ({Format.Bytes(items[0].Size)}). الحد {Format.Bytes(delivery.MaxFileBytes)}.")
            : BuildResult.Ok(new ComputerAction(ComputerOperation.SendFile) { Sources = items });
    }

    /// <summary>
    /// Why policy refuses this exact action, or null if it may proceed (the class - low-risk or approval - is separate). The classifier,
    /// the bridge and the runtime all ask this again, so nothing depends on how the action was formed.
    /// </summary>
    public string? DenyReason(ComputerAction action)
    {
        if (!action.IsWellFormed)
        {
            return "That is not a valid computer action.";
        }

        if (action.Operation is ComputerOperation.OpenItem or ComputerOperation.OpenWith
            && action.Sources[0] is { IsDirectory: false } file && PathPolicy.IsExecutable(file.Path))
        {
            return "This kind of file is not run directly, for safety.";
        }

        if (action.Operation is ComputerOperation.WriteText or ComputerOperation.AppendText or ComputerOperation.ReplaceText
            && PathPolicy.IsExecutable(action.Destination))
        {
            return "Programs and scripts are not written by JARVIS.";
        }

        if (action.Operation == ComputerOperation.RestoreRecycled
            && Policy.Evaluate(action.Argument, PathUse.Mutate) is var restore && restore != PathVerdict.Allowed)
        {
            return PathPolicy.Reason(restore);
        }

        if (action.Operation == ComputerOperation.Screenshot && !PathPolicy.IsUnder(action.Destination, Environment.TempDirectory)
            && !PathPolicy.IsUnder(action.Destination, Environment.ScreenshotDirectory))
        {
            return "Screenshots are only written to JARVIS's own capture folders.";
        }

        return Operations.CheckPaths(action)?.Message;
    }

    /// <summary>The window handle for a window id, for a window screenshot.</summary>
    public static long? HandleOf(DesktopControl desktop, string windowId) => desktop.WindowById(windowId)?.Handle;
}
