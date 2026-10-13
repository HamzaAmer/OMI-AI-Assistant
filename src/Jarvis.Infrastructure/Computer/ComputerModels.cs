using System.Globalization;
using System.Text;

namespace Jarvis.Infrastructure.Computer;

/// <summary>The closed set of computer-control changes. There is no operation that takes a command, a script or an executable.</summary>
public enum ComputerOperation
{
    CreateFolder,
    WriteText,
    AppendText,
    ReplaceText,
    Copy,
    Move,
    Rename,
    Recycle,
    DeletePermanent,
    RestoreRecycled,
    EmptyRecycleBin,
    ArchiveCreate,
    ArchiveExtract,
    OpenItem,
    OpenFolder,
    RevealItem,
    OpenWith,
    Screenshot,
    SendFile,
}

public enum ComputerRisk
{
    /// <summary>Runs without a tap, still through Policy, Audit and the runtime.</summary>
    LowRisk,

    /// <summary>Needs the owner's approval of exactly this action and exactly this set of items.</summary>
    ApprovalRequired,
}

/// <summary>
/// One item an action works on, with the state it had when the action was formed. The runtime compares it with the live item right
/// before acting, so an approval for "these 3 files" can never run against different files.
/// </summary>
public sealed record ComputerItem(string Path, bool IsDirectory, long Size, int Count, long ModifiedTicks)
{
    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\')) is { Length: > 0 } name ? name : Path;
}

/// <summary>
/// One typed, fully resolved computer action: concrete canonical paths, the state of every source item, and nothing open-ended.
/// The canonical text is what the protected invocation carries. Text content is carried (base64) but the audit text shows only its length.
/// </summary>
public sealed record ComputerAction(ComputerOperation Operation)
{
    public const int MaxItems = 200;
    public const int MaxTextCharacters = 20_000;

    public IReadOnlyList<ComputerItem> Sources { get; init; } = [];

    /// <summary>The destination: a new path, a folder to copy into, the new full path of a rename, an archive, a screenshot file.</summary>
    public string Destination { get; init; } = string.Empty;

    /// <summary>Text to write, or nothing.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>An application id (open with), a window id or "desktop" (screenshot), or the original path (restore).</summary>
    public string Argument { get; init; } = string.Empty;

    /// <summary>Replace an existing destination. Always needs the owner's approval.</summary>
    public bool Overwrite { get; init; }

    /// <summary>For a restore: the item is one JARVIS itself recycled (its own recent delete).</summary>
    public bool OwnItem { get; init; }

    /// <summary>For a replace-text: the file is a scratch file JARVIS created.</summary>
    public bool ScratchFile { get; init; }

    public long TotalBytes => Sources.Sum(s => s.Size);

    public int TotalCount => Sources.Sum(s => s.Count);

    public ComputerRisk Risk => Operation switch
    {
        ComputerOperation.Recycle or ComputerOperation.DeletePermanent or ComputerOperation.EmptyRecycleBin => ComputerRisk.ApprovalRequired,
        ComputerOperation.ReplaceText => ScratchFile ? ComputerRisk.LowRisk : ComputerRisk.ApprovalRequired,
        ComputerOperation.RestoreRecycled => OwnItem && !Overwrite ? ComputerRisk.LowRisk : ComputerRisk.ApprovalRequired,
        ComputerOperation.Copy or ComputerOperation.Move or ComputerOperation.ArchiveExtract when Overwrite => ComputerRisk.ApprovalRequired,
        ComputerOperation.Move when Sources.Count > 50 => ComputerRisk.ApprovalRequired,
        _ => ComputerRisk.LowRisk,
    };

    /// <summary>The resources this action works on. Actions with overlapping paths take turns; independent ones run side by side.</summary>
    public IReadOnlyList<string> ResourceKeys
    {
        get
        {
            var keys = new List<string>();
            switch (Operation)
            {
                case ComputerOperation.Screenshot:
                    return ["screen:capture"];
                case ComputerOperation.EmptyRecycleBin:
                    return ["fs:recyclebin"];
                case ComputerOperation.RestoreRecycled:
                    keys.Add("fs:recyclebin");
                    keys.Add("fs:" + PathPolicy.Key(Argument));
                    break;
                case ComputerOperation.ArchiveCreate:
                    keys.Add("archive:" + PathPolicy.Key(Destination));
                    break;
                case ComputerOperation.ArchiveExtract:
                    keys.Add("archive:" + PathPolicy.Key(Sources[0].Path));
                    break;
            }

            keys.AddRange(Sources.Select(s => "fs:" + PathPolicy.Key(s.Path)));
            if (Destination.Length > 0 && Operation != ComputerOperation.OpenWith)
            {
                keys.Add("fs:" + PathPolicy.Key(Destination));
            }

            return [.. keys.Distinct()];
        }
    }

    public string Canonical
    {
        get
        {
            var builder = new StringBuilder();
            builder.Append("op=").Append(OperationCode(Operation)).Append('\n');
            builder.Append("over=").Append(Overwrite ? '1' : '0').Append('\n');
            builder.Append("own=").Append(OwnItem ? '1' : '0').Append('\n');
            builder.Append("scratch=").Append(ScratchFile ? '1' : '0').Append('\n');
            builder.Append("dest=").Append(Destination).Append('\n');
            builder.Append("arg=").Append(Argument).Append('\n');
            builder.Append("text64=").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(Text)));
            foreach (var item in Sources)
            {
                builder.Append("\nsrc=")
                    .Append(item.Size.ToString(CultureInfo.InvariantCulture)).Append('|')
                    .Append(item.Count.ToString(CultureInfo.InvariantCulture)).Append('|')
                    .Append(item.ModifiedTicks.ToString(CultureInfo.InvariantCulture)).Append('|')
                    .Append(item.IsDirectory ? 'd' : 'f').Append('|')
                    .Append(item.Path);
            }

            return builder.ToString();
        }
    }

    /// <summary>What the audit trail records: the operation and the paths and sizes. Written text appears only as its length.</summary>
    public string AuditText
    {
        get
        {
            var builder = new StringBuilder();
            builder.Append(OperationCode(Operation));
            if (Overwrite)
            {
                builder.Append(" (replace)");
            }

            foreach (var item in Sources.Take(10))
            {
                builder.Append(" | ").Append(item.IsDirectory ? "folder " : "file ").Append(item.Path)
                    .Append(" (").Append(item.Count).Append(" items, ").Append(item.Size).Append(" bytes)");
            }

            if (Sources.Count > 10)
            {
                builder.Append(" | +").Append(Sources.Count - 10).Append(" more");
            }

            if (Destination.Length > 0)
            {
                builder.Append(" -> ").Append(Destination);
            }

            if (Operation == ComputerOperation.RestoreRecycled)
            {
                builder.Append(" | ").Append(Argument);
            }

            if (Text.Length > 0)
            {
                builder.Append(" | text of ").Append(Text.Length).Append(" characters");
            }

            return builder.ToString();
        }
    }

    /// <summary>The plain description the owner sees in an approval and JARVIS uses in answers.</summary>
    public string Describe
    {
        get
        {
            var subject = SubjectText(includeSize: Operation is not (ComputerOperation.OpenItem or ComputerOperation.OpenFolder or ComputerOperation.RevealItem or ComputerOperation.OpenWith));
            return Operation switch
            {
                ComputerOperation.CreateFolder => $"Create the folder \"{System.IO.Path.GetFileName(Destination)}\" in {FolderLabel(System.IO.Path.GetDirectoryName(Destination))}",
                ComputerOperation.WriteText => $"Create the text file \"{System.IO.Path.GetFileName(Destination)}\" in {FolderLabel(System.IO.Path.GetDirectoryName(Destination))}",
                ComputerOperation.AppendText => $"Add text to \"{System.IO.Path.GetFileName(Destination)}\"",
                ComputerOperation.ReplaceText => $"Replace the whole content of \"{System.IO.Path.GetFileName(Destination)}\" in {FolderLabel(System.IO.Path.GetDirectoryName(Destination))}? The old content will be lost.",
                ComputerOperation.Copy => $"Copy {subject} to {FolderLabel(Destination)}{(Overwrite ? " and REPLACE what is already there" : string.Empty)}",
                ComputerOperation.Move => $"Move {subject} to {FolderLabel(Destination)}{(Overwrite ? " and REPLACE what is already there" : string.Empty)}",
                ComputerOperation.Rename => $"Rename \"{Sources[0].Name}\" to \"{System.IO.Path.GetFileName(Destination)}\"",
                ComputerOperation.Recycle => $"Move {subject} to the Recycle Bin?",
                ComputerOperation.DeletePermanent => $"PERMANENTLY delete {subject}? This cannot be undone and nothing goes to the Recycle Bin.",
                ComputerOperation.RestoreRecycled => $"Restore \"{System.IO.Path.GetFileName(Argument)}\" from the Recycle Bin to {FolderLabel(System.IO.Path.GetDirectoryName(Argument))}" + (OwnItem ? string.Empty : "?"),
                ComputerOperation.EmptyRecycleBin => "Empty the Recycle Bin? This permanently deletes its contents.",
                ComputerOperation.ArchiveCreate => $"Compress {subject} into the ZIP \"{System.IO.Path.GetFileName(Destination)}\"",
                ComputerOperation.ArchiveExtract => $"Extract \"{Sources[0].Name}\" into {FolderLabel(Destination)}{(Overwrite ? " and REPLACE files that already exist" : string.Empty)}",
                ComputerOperation.OpenItem => $"Open {subject}",
                ComputerOperation.OpenFolder => $"Open the folder {FolderLabel(Sources[0].Path)}",
                ComputerOperation.RevealItem => $"Show {subject} in File Explorer",
                ComputerOperation.OpenWith => $"Open {subject} in another application",
                ComputerOperation.Screenshot => Argument == "desktop" ? "Take a screenshot of the screen" : "Take a screenshot of a window",
                _ => $"Send {subject} to you here",
            };
        }
    }

    public static string OperationCode(ComputerOperation operation) => operation switch
    {
        ComputerOperation.CreateFolder => "create-folder",
        ComputerOperation.WriteText => "write-text",
        ComputerOperation.AppendText => "append-text",
        ComputerOperation.ReplaceText => "replace-text",
        ComputerOperation.Copy => "copy",
        ComputerOperation.Move => "move",
        ComputerOperation.Rename => "rename",
        ComputerOperation.Recycle => "recycle",
        ComputerOperation.DeletePermanent => "delete-permanent",
        ComputerOperation.RestoreRecycled => "restore",
        ComputerOperation.EmptyRecycleBin => "empty-bin",
        ComputerOperation.ArchiveCreate => "zip-create",
        ComputerOperation.ArchiveExtract => "zip-extract",
        ComputerOperation.OpenItem => "open",
        ComputerOperation.OpenFolder => "open-folder",
        ComputerOperation.RevealItem => "reveal",
        ComputerOperation.OpenWith => "open-with",
        ComputerOperation.Screenshot => "screenshot",
        _ => "send-file",
    };

    /// <summary>Parses the canonical form. Anything that is not exactly one known action with well-formed fields is null.</summary>
    public static ComputerAction? TryParse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        ComputerOperation? operation = null;
        bool? overwrite = null, own = null, scratch = null;
        string? destination = null, argument = null, text64 = null;
        var sources = new List<ComputerItem>();

        foreach (var line in text.Split('\n'))
        {
            var equals = line.IndexOf('=');
            if (equals <= 0)
            {
                return null;
            }

            var key = line[..equals];
            var value = line[(equals + 1)..];
            switch (key)
            {
                case "op" when operation is null:
                    foreach (var candidate in Enum.GetValues<ComputerOperation>())
                    {
                        if (OperationCode(candidate) == value)
                        {
                            operation = candidate;
                        }
                    }

                    if (operation is null)
                    {
                        return null;
                    }

                    break;
                case "over" when overwrite is null && value is "0" or "1":
                    overwrite = value == "1";
                    break;
                case "own" when own is null && value is "0" or "1":
                    own = value == "1";
                    break;
                case "scratch" when scratch is null && value is "0" or "1":
                    scratch = value == "1";
                    break;
                case "dest" when destination is null:
                    destination = value;
                    break;
                case "arg" when argument is null:
                    argument = value;
                    break;
                case "text64" when text64 is null:
                    text64 = value;
                    break;
                case "src" when sources.Count < MaxItems:
                    var parts = value.Split('|', 5);
                    if (parts.Length != 5
                        || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                        || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                        || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                        || parts[3] is not ("d" or "f")
                        || parts[4].Length == 0)
                    {
                        return null;
                    }

                    sources.Add(new ComputerItem(parts[4], parts[3] == "d", size, count, ticks));
                    break;
                default:
                    return null;
            }
        }

        if (operation is null || overwrite is null || own is null || scratch is null || destination is null || argument is null || text64 is null)
        {
            return null;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(text64));
        }
        catch (FormatException)
        {
            return null;
        }

        if (decoded.Length > MaxTextCharacters)
        {
            return null;
        }

        var action = new ComputerAction(operation.Value)
        {
            Sources = sources,
            Destination = destination,
            Argument = argument,
            Text = decoded,
            Overwrite = overwrite.Value,
            OwnItem = own.Value,
            ScratchFile = scratch.Value,
        };
        return action.IsWellFormed ? action : null;
    }

    /// <summary>The shape each operation requires. Paths are validated again by policy; this only keeps the form meaningful.</summary>
    public bool IsWellFormed => Operation switch
    {
        ComputerOperation.CreateFolder => Sources.Count == 0 && Destination.Length > 0,
        ComputerOperation.WriteText or ComputerOperation.AppendText or ComputerOperation.ReplaceText => Sources.Count <= 1 && Destination.Length > 0,
        ComputerOperation.Copy or ComputerOperation.Move => Sources.Count >= 1 && Destination.Length > 0 && Argument is "into" or "as" or "into-keep",
        ComputerOperation.Rename => Sources.Count == 1 && Destination.Length > 0,
        ComputerOperation.Recycle or ComputerOperation.DeletePermanent => Sources.Count >= 1,
        ComputerOperation.RestoreRecycled => Argument.Length > 0,
        ComputerOperation.EmptyRecycleBin => Sources.Count == 0,
        ComputerOperation.ArchiveCreate => Sources.Count >= 1 && Destination.Length > 0,
        ComputerOperation.ArchiveExtract => Sources.Count == 1 && Destination.Length > 0,
        ComputerOperation.OpenItem or ComputerOperation.OpenFolder or ComputerOperation.RevealItem or ComputerOperation.SendFile => Sources.Count == 1,
        ComputerOperation.OpenWith => Sources.Count == 1 && Argument.Length > 0,
        ComputerOperation.Screenshot => Argument.Length > 0 && Destination.Length > 0,
        _ => false,
    };

    private string SubjectText(bool includeSize = true)
    {
        if (Sources.Count == 0)
        {
            return "the item";
        }

        var where = FolderLabel(System.IO.Path.GetDirectoryName(Sources[0].Path.TrimEnd('\\')));
        var size = Format.Bytes(TotalBytes);
        if (Sources.Count == 1)
        {
            var one = Sources[0];
            if (!includeSize)
            {
                return one.IsDirectory ? $"the folder \"{one.Name}\" in {where}" : $"\"{one.Name}\" in {where}";
            }

            return one.IsDirectory
                ? $"the folder \"{one.Name}\" in {where} ({one.Count} items, {size})"
                : $"\"{one.Name}\" in {where} ({size})";
        }

        var names = string.Join(", ", Sources.Take(5).Select(s => "\"" + s.Name + "\""));
        var more = Sources.Count > 5 ? $" and {Sources.Count - 5} more" : string.Empty;
        return $"{Sources.Count} items ({names}{more}) from {where}, {TotalCount} files in total, {size}";
    }

    private static string FolderLabel(string? path) => string.IsNullOrEmpty(path) ? "this PC" : "\"" + path + "\"";
}

/// <summary>Human sizes for answers and approvals.</summary>
public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value.ToString(value >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture)} {units[unit]}";
    }
}

public enum EntrySort
{
    Name,
    Modified,
    Size,
}

/// <summary>A listed or found file or folder as the owner sees it. <see cref="Id"/> is an opaque handle valid for a while.</summary>
public sealed record FileEntry(string Id, string Name, string Location, bool IsDirectory, long Size, DateTimeOffset Modified, bool IsLink, string Kind);

/// <summary>A recycled item as the Recycle Bin records it.</summary>
public sealed record RecycledItem(string OriginalPath, long Size, DateTimeOffset DeletedAt, string StoredPath, bool IsDirectory);

public sealed record RecycleBinStatus(int Items, long Bytes);

/// <summary>What happened to a computer action, in terms the answer can use. Never an exception text, code or path of internals.</summary>
public enum ComputerStatus
{
    Done,

    /// <summary>Some items were done and some were not. Known exactly.</summary>
    Partial,

    /// <summary>The destination already exists and replacing was not authorized.</summary>
    Conflict,

    /// <summary>A source is gone or changed since it was shown or approved.</summary>
    Changed,

    NotFound,

    /// <summary>Policy refused the path or kind (protected, sensitive, executable).</summary>
    Refused,

    NoSpace,

    /// <summary>Windows denied access.</summary>
    AccessDenied,

    /// <summary>In use by another program.</summary>
    InUse,

    Cancelled,

    /// <summary>Something went wrong and nothing was changed.</summary>
    Failed,

    /// <summary>It may or may not have happened and could not be established.</summary>
    Unknown,
}

public sealed record ComputerOutcome(ComputerStatus Status, string Message, int ItemsDone = 0, int ItemsTotal = 0, long Bytes = 0, string? Path = null)
{
    public bool Succeeded => Status is ComputerStatus.Done;
}
