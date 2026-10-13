using System.Globalization;
using Jarvis.Brain;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Desktop;

namespace Jarvis.Infrastructure.Windows;

/// <summary>
/// The computer-control tools: files and folders, search and storage, archives, the Recycle Bin, screenshots and sending a file to the
/// owner. Reads are bounded and run automatically. Every change is built into one typed, fully resolved action (concrete paths, the
/// state of each item) and handed to the protected executor; what needs the owner's approval is decided by code from that action, not
/// by the model, and the approval shows the exact items. Descriptions are kept short on purpose: they travel with every model request.
/// </summary>
public static class ComputerTools
{
    private static readonly ToolParameter PathParameter = new("path", "File or folder: a name, an f-id from a listing, Desktop\\name, or a full path.", ToolParameterKind.String, true, 400);

    public static IEnumerable<ToolDefinition> Create(
        ComputerControl computer, IReversibleActionExecutor actions, IApplicationCatalog catalog, DesktopControl desktop)
    {
        // ------------------------------------------------------------ reads

        yield return new ToolDefinition(
            ComputerToolNames.List,
            "List a folder's contents (each entry has an f-id to refer to it later). path: a folder name like Desktop/Downloads/Documents or a full path.",
            [PathParameter,
                new ToolParameter("sort", "name, date or size.", ToolParameterKind.String, false, 8),
                new ToolParameter("order", "asc or desc.", ToolParameterKind.String, false, 5),
                new ToolParameter("limit", "How many entries (1-100, default 30).", ToolParameterKind.Integer, false, Min: 1, Max: 100)],
            ToolSafety.ReadOnlySafe,
            (args, ct) => Task.Run(() => ListFolder(computer, args), ct),
            args => $"List the folder '{args.GetString("path")}'");

        yield return new ToolDefinition(
            ComputerToolNames.Info,
            "Details of a file or folder: kind, size (folders: items and total size), dates.",
            [PathParameter],
            ToolSafety.ReadOnlySafe,
            (args, ct) => Task.Run(() => ItemDetails(computer, args, ct), ct),
            args => $"Get details of '{args.GetString("path")}'");

        yield return new ToolDefinition(
            ComputerToolNames.Search,
            "Find files or folders by name (parts), extension, recency or size, in the owner's folders or in root. Returns f-ids. Use sort=date order=desc for recent files, sort=size order=desc for the largest.",
            [new ToolParameter("name", "Part(s) of the name.", ToolParameterKind.String, false, 100),
                new ToolParameter("extension", "For example pdf.", ToolParameterKind.String, false, 12),
                new ToolParameter("kind", "file, folder or any (default any).", ToolParameterKind.String, false, 8),
                new ToolParameter("root", "Folder to search in (default: Desktop, Downloads, Documents, Pictures, Videos, Music).", ToolParameterKind.String, false, 400),
                new ToolParameter("days", "Only items modified within this many days.", ToolParameterKind.Integer, false, Min: 1, Max: 3650),
                new ToolParameter("sort", "name, date or size.", ToolParameterKind.String, false, 8),
                new ToolParameter("order", "asc or desc.", ToolParameterKind.String, false, 5),
                new ToolParameter("limit", "How many results (1-50, default 15).", ToolParameterKind.Integer, false, Min: 1, Max: 50)],
            ToolSafety.ReadOnlySafe,
            (args, ct) => Task.Run(() => SearchFiles(computer, args, ct), ct),
            args => $"Search for '{args.GetString("name")}'");

        yield return new ToolDefinition(
            ComputerToolNames.ReadText,
            "Read the text of a plain-text or source file (bounded). Only when the owner asks to see or use its content. Binary and credential files are refused.",
            [PathParameter, new ToolParameter("max_chars", "Up to 8000, default 4000.", ToolParameterKind.Integer, false, Min: 100, Max: 8000)],
            ToolSafety.ReadOnlySafe,
            (args, ct) => Task.Run(() => ReadFile(computer, args), ct),
            args => $"Read the file '{args.GetString("path")}'");

        yield return new ToolDefinition(
            ComputerToolNames.Storage,
            "Storage report. view: drives (free/used space of each drive), files (largest files under root), folders (largest folders under root). Read-only; never deletes anything.",
            [new ToolParameter("view", "drives, files or folders.", ToolParameterKind.String, true, 8),
                new ToolParameter("root", "Folder or drive for files/folders (default Downloads). Results stay inside it.", ToolParameterKind.String, false, 400),
                new ToolParameter("scope", "all_drives ONLY when the owner asks about the whole computer.", ToolParameterKind.String, false, 12),
                new ToolParameter("limit", "How many entries (1-30, default 10).", ToolParameterKind.Integer, false, Min: 1, Max: 30)],
            ToolSafety.ReadOnlySafe,
            (args, ct) => Task.Run(() => StorageReport(computer, args, ct), ct),
            args => $"Storage report ({args.GetString("view")})");

        yield return new ToolDefinition(
            ComputerToolNames.RecycleBin,
            "The Recycle Bin: item count, total size and the most recent items with their original locations.",
            [],
            ToolSafety.ReadOnlySafe,
            (_, _) => Task.FromResult(RecycleBinState(computer)),
            _ => "Read the Recycle Bin");

        yield return new ToolDefinition(
            ComputerToolNames.ArchiveList,
            "List what is inside a ZIP file without extracting it.",
            [new ToolParameter("path", "The ZIP file.", ToolParameterKind.String, true, 400)],
            ToolSafety.ReadOnlySafe,
            (args, ct) => Task.Run(() => ListArchive(computer, args), ct),
            args => $"List the ZIP '{args.GetString("path")}'");

        yield return new ToolDefinition(
            ComputerToolNames.TopProcesses,
            "What uses the most CPU or memory right now (by process name, top N). Read-only.",
            [new ToolParameter("by", "cpu or memory (default memory).", ToolParameterKind.String, false, 8),
                new ToolParameter("limit", "How many (1-20, default 8).", ToolParameterKind.Integer, false, Min: 1, Max: 20)],
            ToolSafety.ReadOnlySafe,
            (args, ct) => Task.Run(() => TopProcesses(computer, args, ct), ct),
            _ => "Read resource usage");

        yield return new ToolDefinition(
            ComputerToolNames.Operations,
            "Progress of file operations running now (copy, move, ZIP).",
            [],
            ToolSafety.ReadOnlySafe,
            (_, _) => Task.FromResult(Operations(computer)),
            _ => "Read file operation progress");

        // ------------------------------------------------------------ changes (typed, resolved, protected)

        yield return Change(ComputerToolNames.CreateFolder, "Create a new folder. path: e.g. Desktop\\University. Never replaces anything.",
            [PathParameter], computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.WriteText,
            "Write a text file. mode: create (new file, default; never overwrites), append, or replace (needs approval). Text only; no scripts or programs.",
            [PathParameter,
                new ToolParameter("text", "The text content.", ToolParameterKind.String, true, ComputerAction.MaxTextCharacters),
                new ToolParameter("mode", "create, append or replace.", ToolParameterKind.String, false, 8)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.Copy,
            "Copy files or folders. source: names/f-ids separated by ';'. destination: an existing folder, or a new full path for a renamed copy. If the target exists nothing is replaced unless conflict=replace (approval) or keep_both.",
            [new ToolParameter("source", "Item(s), separated by ';'.", ToolParameterKind.String, true, 1500),
                new ToolParameter("destination", "Folder or new path.", ToolParameterKind.String, true, 400),
                new ToolParameter("conflict", "ask (default), replace or keep_both.", ToolParameterKind.String, false, 10)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.Move,
            "Move files or folders to an existing folder (or to a new full path). Nothing is replaced unless conflict=replace (approval) or keep_both.",
            [new ToolParameter("source", "Item(s), separated by ';'.", ToolParameterKind.String, true, 1500),
                new ToolParameter("destination", "Folder or new path.", ToolParameterKind.String, true, 400),
                new ToolParameter("conflict", "ask (default), replace or keep_both.", ToolParameterKind.String, false, 10)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.Rename,
            "Rename one file or folder (same folder). The file's extension is kept unless the new name has its own.",
            [PathParameter, new ToolParameter("new_name", "The new name only, no folder.", ToolParameterKind.String, true, 200)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.Delete,
            "Delete files or folders: sends them to the Recycle Bin and ALWAYS needs the owner's approval. path: items separated by ';'. permanent=yes ONLY when the owner explicitly says permanently/نهائياً.",
            [new ToolParameter("path", "Item(s), separated by ';'.", ToolParameterKind.String, true, 1500),
                new ToolParameter("permanent", "yes only if explicitly requested.", ToolParameterKind.String, false, 5)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.RestoreRecycled,
            "Restore an item from the Recycle Bin to its original place (by name or original path).",
            [new ToolParameter("item", "File name or original path.", ToolParameterKind.String, true, 400)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.EmptyRecycleBin,
            "Empty the Recycle Bin (permanent; always needs the owner's approval).",
            [], computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.ArchiveCreate,
            "Compress files or folders into a new ZIP. source: items separated by ';'. destination optional (a folder or a .zip path).",
            [new ToolParameter("source", "Item(s), separated by ';'.", ToolParameterKind.String, true, 1500),
                new ToolParameter("destination", "Folder or .zip path.", ToolParameterKind.String, false, 400)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.ArchiveExtract,
            "Extract a ZIP into a folder (default: a new folder next to it; 'here' = its folder). Nothing is overwritten unless overwrite=yes (approval).",
            [new ToolParameter("archive", "The ZIP file.", ToolParameterKind.String, true, 400),
                new ToolParameter("destination", "Target folder.", ToolParameterKind.String, false, 400),
                new ToolParameter("overwrite", "yes to replace existing files.", ToolParameterKind.String, false, 5)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.Open,
            "Open a file with its normal app, open a folder, or show an item in Explorer (how: open, folder, reveal). app optional: open the file in a named installed app. Programs and scripts are never run.",
            [PathParameter,
                new ToolParameter("how", "open, folder or reveal.", ToolParameterKind.String, false, 8),
                new ToolParameter("app", "Installed application name.", ToolParameterKind.String, false, 64)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.Screenshot,
            "Take a screenshot of the whole screen or one window, ONLY when the owner explicitly asks. target: omit for the screen, or an application/window name.",
            [new ToolParameter("target", "Application or window name; omit for the whole screen.", ToolParameterKind.String, false, 64)],
            computer, actions, catalog, desktop);

        yield return Change(ComputerToolNames.SendFile,
            "Send one existing file to the owner in this chat, ONLY when the owner explicitly asks for it. Not folders (zip them first). Credential or key files are refused.",
            [PathParameter], computer, actions, catalog, desktop);
    }

    private static ToolDefinition Change(
        string name, string description, IReadOnlyList<ToolParameter> parameters, ComputerControl computer,
        IReversibleActionExecutor actions, IApplicationCatalog catalog, DesktopControl desktop) =>
        new(
            name,
            description,
            parameters,
            ToolSafety.ReversibleAction,
            async (args, ct) => await ExecuteAsync(name, args, computer, actions, catalog, desktop, ct),
            args => DescribeFor(name, args, computer, catalog, desktop),
            (args, _) => Task.FromResult(computer.Build(name, args, catalog, desktop) is { Error: { } error } ? ToolResult.Error(error) : null),
            args => computer.Build(name, args, catalog, desktop) is { Action.Risk: ComputerRisk.LowRisk } ? ToolSafety.LowRiskAction : ToolSafety.ReversibleAction);

    private static string DescribeFor(string tool, ToolArguments args, ComputerControl computer, IApplicationCatalog catalog, DesktopControl desktop)
    {
        if (computer.Build(tool, args, catalog, desktop).Action is not { } action)
        {
            return "Change files on this computer";
        }

        // The prompt the owner sees is remembered: what runs after the tap must still be exactly this action on exactly these items.
        computer.RememberApproved(ApprovalFingerprint.Of(tool, args), action.Canonical);
        return action.Describe;
    }

    private static async Task<ToolResult> ExecuteAsync(
        string tool, ToolArguments args, ComputerControl computer, IReversibleActionExecutor actions, IApplicationCatalog catalog,
        DesktopControl desktop, CancellationToken cancellationToken)
    {
        var result = await actions.ExecuteAsync(tool, args, cancellationToken);
        if (!result.Success || tool != ComputerToolNames.Screenshot)
        {
            return result;
        }

        // A screenshot is delivered to the owner where they asked from and the temporary copy is removed; locally it stays in the
        // JARVIS screenshots folder.
        if (computer.Delivery is { CanDeliver: true } delivery && ScreenshotPathFrom(result.Content) is { } file)
        {
            return await Deliver(computer, delivery, file, cancellationToken);
        }

        return result;
    }

    private static string? ScreenshotPathFrom(string content)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(content);
            return document.RootElement.TryGetProperty("path", out var path) ? path.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static async Task<ToolResult> Deliver(ComputerControl computer, IOwnerDelivery delivery, string file, CancellationToken cancellationToken)
    {
        try
        {
            var sent = await delivery.SendPhotoAsync(file, string.Empty, cancellationToken);
            return sent
                ? ToolResult.Ok(new { status = "success", delivered = true, note = "The screenshot was sent to the owner in this chat." })
                : ToolResult.Error("التقطت الصورة لكن ما قدرتش أرسلها.");
        }
        finally
        {
            try
            {
                if (File.Exists(file) && PathPolicy.IsUnder(file, computer.Environment.TempDirectory))
                {
                    File.Delete(file);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // A temporary copy that cannot be removed now is only clutter in the temp folder.
            }
        }
    }

    // ------------------------------------------------------------------ read implementations

    private static string Stamp(DateTimeOffset when) => when.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static EntrySort SortOf(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "date" or "modified" or "time" => EntrySort.Modified,
        "size" => EntrySort.Size,
        _ => EntrySort.Name,
    };

    private static bool Descending(string? order, EntrySort sort) =>
        order?.Trim().ToLowerInvariant() is { Length: > 0 } text ? text == "desc" : sort != EntrySort.Name;

    private static object Row(FileEntry e) => new
    {
        id = e.Id,
        name = e.Name,
        folder = e.IsDirectory,
        kind = e.Kind,
        size = e.IsDirectory ? null : Format.Bytes(e.Size),
        modified = Stamp(e.Modified),
        location = e.Location,
    };

    private static ToolResult ListFolder(ComputerControl computer, ToolArguments args)
    {
        switch (computer.Resolver.Resolve(args.GetString("path"), PathUse.List, true))
        {
            case PathResolution.Found found when Directory.Exists(found.Path):
                try
                {
                    var sort = SortOf(args.GetString("sort"));
                    var listing = computer.Reads.List(found.Path, sort, Descending(args.GetString("order"), sort), args.GetInt("limit") ?? ComputerReads.DefaultListLimit);
                    return ToolResult.Ok(new
                    {
                        folder = listing.Folder,
                        total = listing.Total,
                        folders = listing.Folders,
                        files = listing.Files,
                        shown = listing.Entries.Count,
                        more = listing.Truncated,
                        entries = listing.Entries.Select(Row).ToArray(),
                    });
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    return ToolResult.Error("ما قدرتش أقرأ هذا المجلد بسبب صلاحيات Windows.");
                }

            case PathResolution.Found:
                return ToolResult.Error("هذا ملف وليس مجلداً. استخدم fs_info أو fs_read_text.");
            default:
                return Failure(computer.Resolver.Resolve(args.GetString("path"), PathUse.List, true), computer);
        }
    }

    private static ToolResult Failure(PathResolution resolution, ComputerControl computer) => resolution switch
    {
        PathResolution.Ambiguous ambiguous => ToolResult.Error(
            ambiguous.Message + " " + string.Join(" | ", ambiguous.Candidates.Take(6).Select(c => $"{computer.Handles.Issue(c)} = {c}"))),
        PathResolution.NotFound notFound => ToolResult.Error(notFound.Message),
        PathResolution.Refused refused => ToolResult.Error(refused.Message),
        _ => ToolResult.Error("مسار غير صالح."),
    };

    private static ToolResult ItemDetails(ComputerControl computer, ToolArguments args, CancellationToken ct)
    {
        var resolution = computer.Resolver.Resolve(args.GetString("path"), PathUse.List, true);
        if (resolution is not PathResolution.Found found)
        {
            return Failure(resolution, computer);
        }

        var info = computer.Reads.Info(found.Path, ct);
        return ToolResult.Ok(new
        {
            id = computer.Handles.Issue(info.Path),
            name = info.Name,
            location = info.Location,
            folder = info.IsDirectory,
            kind = info.Kind,
            size = Format.Bytes(info.Bytes),
            files = info.IsDirectory ? info.Files : (int?)null,
            folders = info.IsDirectory ? info.Folders : (int?)null,
            sizeIsPartial = info.SizeIsPartial,
            created = Stamp(info.Created),
            modified = Stamp(info.Modified),
            isLink = info.IsLink,
            isProgram = info.IsExecutable,
            readOnly = info.ReadOnly,
            hidden = info.Hidden,
        });
    }

    private static ToolResult SearchFiles(ComputerControl computer, ToolArguments args, CancellationToken ct)
    {
        var roots = new List<string>();
        if (args.GetString("root") is { Length: > 0 } rootText)
        {
            foreach (var token in rootText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var resolution = computer.Resolver.Resolve(token, PathUse.List, true);
                if (resolution is not PathResolution.Found found || !Directory.Exists(found.Path))
                {
                    return resolution is PathResolution.Found ? ToolResult.Error("root يجب أن يكون مجلداً.") : Failure(resolution, computer);
                }

                roots.Add(found.Path);
            }
        }
        else
        {
            roots.AddRange(computer.Environment.Folders.Values.Where(Directory.Exists));
        }

        if (roots.Count == 0)
        {
            return ToolResult.Error("لا توجد مجلدات للبحث فيها.");
        }

        var name = args.GetString("name");
        var extension = args.GetString("extension");
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(extension) && args.GetInt("days") is null && args.GetString("sort") is null)
        {
            return ToolResult.Error("حدد اسماً أو امتداداً أو فترة زمنية للبحث.");
        }

        var kind = args.GetString("kind")?.Trim().ToLowerInvariant() is "file" or "folder" ? args.GetString("kind")!.Trim().ToLowerInvariant() : "any";
        var sort = SortOf(args.GetString("sort"));
        var result = computer.Reads.Search(
            new SearchQuery(name, extension, kind, roots, args.GetInt("days"), sort, Descending(args.GetString("order"), sort), args.GetInt("limit") ?? 15), ct);
        if (result.Dropped > 0)
        {
            computer.Diagnose($"search returned {result.Dropped} result(s) outside the requested roots; dropped");
            if (result.Dropped >= 3)
            {
                return ToolResult.Error("تعذّر التحقق من نطاق نتائج البحث، لذلك لم أعرضها.");
            }
        }

        return ToolResult.Ok(new
        {
            within = roots,
            matched = result.Matched,
            shown = result.Entries.Count,
            partial = result.Truncated,
            note = result.Truncated ? "The search stopped at its time or size limit; narrow it with a folder." : null,
            results = result.Entries.Select(Row).ToArray(),
        });
    }

    private static ToolResult ReadFile(ComputerControl computer, ToolArguments args)
    {
        var resolution = computer.Resolver.Resolve(args.GetString("path"), PathUse.Read, true);
        if (resolution is not PathResolution.Found found)
        {
            return Failure(resolution, computer);
        }

        if (!File.Exists(found.Path))
        {
            return ToolResult.Error("هذا مجلد وليس ملفاً.");
        }

        var text = computer.Reads.ReadText(found.Path, args.GetInt("max_chars") ?? 4000);
        return text.Ok
            ? ToolResult.Ok(new { name = Path.GetFileName(found.Path), size = Format.Bytes(text.FileBytes), truncated = text.Truncated, text = text.Text })
            : ToolResult.Error(text.Problem ?? "تعذّرت القراءة.");
    }

    private static ToolResult StorageReport(ComputerControl computer, ToolArguments args, CancellationToken ct)
    {
        var view = args.GetString("view")?.Trim().ToLowerInvariant();
        if (view == "drives")
        {
            var drives = computer.Platform.Volumes.Drives();
            return ToolResult.Ok(new
            {
                drives = drives.Select(d => new
                {
                    drive = d.Root,
                    label = d.Label,
                    total = Format.Bytes(d.TotalBytes),
                    free = Format.Bytes(d.FreeBytes),
                    usedPercent = d.TotalBytes > 0 ? Math.Round(100.0 * (d.TotalBytes - d.FreeBytes) / d.TotalBytes, 1) : 0,
                }).ToArray(),
            });
        }

        if (view is not ("files" or "folders"))
        {
            return ToolResult.Error("view يجب أن يكون drives أو files أو folders.");
        }

        var limit = args.GetInt("limit") ?? 10;
        if (args.GetString("scope")?.Trim().ToLowerInvariant() is "all_drives" or "all" or "computer")
        {
            // Only an explicit machine-wide request looks across drives, one bounded scan per drive.
            return AllDrives(computer, view, limit, ct);
        }

        // A scoped query is scoped: no root means Downloads, an unresolved root is an error, and nothing widens it.
        var rootText = args.GetString("root");
        var resolution = computer.Resolver.Resolve(string.IsNullOrWhiteSpace(rootText) ? "Downloads" : rootText, PathUse.List, true);
        if (resolution is not PathResolution.Found found || !Directory.Exists(found.Path))
        {
            return resolution is PathResolution.Found ? ToolResult.Error("root يجب أن يكون مجلداً.") : Failure(resolution, computer);
        }

        var scan = computer.Storage.Scan(found.Path, limit, TimeSpan.FromSeconds(20), 600_000, ct);
        if (scan.Dropped > 0)
        {
            computer.Diagnose($"storage scan returned {scan.Dropped} result(s) outside the requested root; dropped");
            if (scan.Dropped >= 3)
            {
                return ToolResult.Error("تعذّر التحقق من نطاق نتائج الفحص، لذلك لم أعرضها.");
            }
        }

        object Entry(SizedEntry e) => new
        {
            id = computer.Handles.Issue(e.Path),
            name = Path.GetFileName(e.Path.TrimEnd('\\')) is { Length: > 0 } n ? n : e.Path,
            location = Path.GetDirectoryName(e.Path.TrimEnd('\\')),
            size = Format.Bytes(e.Bytes),
            files = e.IsDirectory ? e.Files : (int?)null,
            modified = Stamp(e.Modified),
        };

        return ToolResult.Ok(new
        {
            root = found.Path,
            scanned = scan.FilesScanned,
            total = Format.Bytes(scan.TotalBytes),
            partial = scan.Truncated,
            skipped = scan.Skipped,
            note = scan.Truncated ? "The scan stopped at its time or size limit, so these are the largest among what was scanned." : null,
            largest = (view == "files" ? scan.LargestFiles : scan.LargestFolders).Select(Entry).ToArray(),
        });
    }

    private static ToolResult AllDrives(ComputerControl computer, string view, int limit, CancellationToken ct)
    {
        var roots = computer.Platform.Volumes.Drives().Select(d => d.Root).ToList();
        var entries = new List<SizedEntry>();
        long total = 0;
        var scanned = 0;
        var partial = false;
        foreach (var root in roots)
        {
            var scan = computer.Storage.Scan(root, limit, TimeSpan.FromSeconds(8), 400_000, ct);
            entries.AddRange(view == "files" ? scan.LargestFiles : scan.LargestFolders);
            total += scan.TotalBytes;
            scanned += scan.FilesScanned;
            partial |= scan.Truncated;
        }

        return ToolResult.Ok(new
        {
            within = roots,
            scanned,
            total = Format.Bytes(total),
            partial,
            note = partial ? "Each drive was scanned within a time limit, so these are the largest among what was scanned." : null,
            largest = entries.OrderByDescending(e => e.Bytes).Take(limit).Select(e => new
            {
                id = computer.Handles.Issue(e.Path),
                name = Path.GetFileName(e.Path.TrimEnd('\\')) is { Length: > 0 } n ? n : e.Path,
                location = Path.GetDirectoryName(e.Path.TrimEnd('\\')),
                size = Format.Bytes(e.Bytes),
                modified = Stamp(e.Modified),
            }).ToArray(),
        });
    }

    private static ToolResult RecycleBinState(ComputerControl computer)
    {
        var status = computer.Platform.RecycleBin.Status();
        var items = computer.Platform.RecycleBin.List(500).OrderByDescending(i => i.DeletedAt).Take(15).ToList();
        return ToolResult.Ok(new
        {
            items = status.Items,
            size = Format.Bytes(status.Bytes),
            recent = items.Select(i => new
            {
                name = Path.GetFileName(i.OriginalPath),
                from = Path.GetDirectoryName(i.OriginalPath),
                size = Format.Bytes(i.Size),
                deleted = Stamp(i.DeletedAt),
                folder = i.IsDirectory,
            }).ToArray(),
        });
    }

    private static ToolResult ListArchive(ComputerControl computer, ToolArguments args)
    {
        var resolution = computer.Resolver.Resolve(args.GetString("path"), PathUse.Read, true);
        if (resolution is not PathResolution.Found found)
        {
            return Failure(resolution, computer);
        }

        if (!File.Exists(found.Path) || !found.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult.Error("هذا ليس ملف ZIP.");
        }

        var listing = computer.Archives.List(found.Path, 40);
        return listing.Problem is not null
            ? ToolResult.Error(listing.Problem)
            : ToolResult.Ok(new
            {
                entries = listing.Total,
                uncompressed = Format.Bytes(listing.UncompressedBytes),
                more = listing.Truncated,
                items = listing.Entries.Select(e => new { name = e.Name, size = e.IsDirectory ? null : Format.Bytes(e.Size) }).ToArray(),
            });
    }

    private static ToolResult TopProcesses(ComputerControl computer, ToolArguments args, CancellationToken ct)
    {
        var byCpu = args.GetString("by")?.Trim().ToLowerInvariant() == "cpu";
        var limit = args.GetInt("limit") ?? 8;
        var usage = computer.Platform.Processes.Sample(TimeSpan.FromMilliseconds(byCpu ? 700 : 150), ct);
        var top = (byCpu ? usage.OrderByDescending(u => u.CpuPercent) : usage.OrderByDescending(u => u.MemoryBytes)).Take(limit).ToList();
        return ToolResult.Ok(new
        {
            by = byCpu ? "cpu" : "memory",
            processes = top.Select(u => new
            {
                name = u.Name,
                instances = u.Instances,
                cpuPercent = u.CpuPercent,
                memory = Format.Bytes(u.MemoryBytes),
                runningMinutes = u.UptimeMinutes,
            }).ToArray(),
        });
    }

    private static ToolResult Operations(ComputerControl computer)
    {
        var active = computer.Progress.Active();
        return ToolResult.Ok(new
        {
            running = active.Count,
            operations = active.Select(a => new { status = a.Text, percent = a.Percent }).ToArray(),
            note = active.Count == 0 ? "No file operation is running." : null,
        });
    }
}
