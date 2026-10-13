using System.Collections.Concurrent;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.Computer;

public enum RecycleResult
{
    Done,

    /// <summary>Too large (or on a drive without a Recycle Bin): it would be deleted for good, so nothing was done.</summary>
    NotRecyclable,

    InUse,
    Denied,
    Failed,
}

/// <summary>The Windows Recycle Bin. A fake in tests so no real bin is touched; the real one in <see cref="WindowsComputerPlatform"/>.</summary>
public interface IRecycleBin
{
    /// <summary>Whether this item can really go to the Recycle Bin (fixed drive, a size the bin accepts).</summary>
    bool CanRecycle(string path, long sizeBytes);

    RecycleResult Recycle(string path);

    IReadOnlyList<RecycledItem> List(int max);

    /// <summary>Moves one recycled item back to <paramref name="destination"/>. False if it could not be restored.</summary>
    bool Restore(RecycledItem item, string destination);

    RecycleBinStatus Status();

    bool Empty();
}

public sealed record DriveSummary(string Root, string Label, string Kind, long TotalBytes, long FreeBytes);

public interface IVolumeInfo
{
    /// <summary>Free bytes on the volume that holds <paramref name="path"/>, or null if unknown.</summary>
    long? FreeBytes(string path);

    /// <summary>A stable key for the volume that holds the path (so a move can tell same-volume from cross-volume).</summary>
    string VolumeOf(string path);

    IReadOnlyList<DriveSummary> Drives();
}

public sealed record CaptureResult(bool Done, int Width, int Height, string? Problem);

public interface IScreenCapture
{
    CaptureResult CaptureScreen(string file);

    CaptureResult CaptureWindow(long handle, string file);
}

/// <summary>Opens items the way Explorer would. It never starts a program path supplied by the model.</summary>
public interface IShellOpener
{
    /// <summary>Opens a file with the program Windows has registered for its type.</summary>
    bool OpenItem(string path);

    bool OpenFolder(string path);

    /// <summary>Opens Explorer with the item selected.</summary>
    bool Reveal(string path);

    /// <summary>Opens a file with a trusted catalog application. Arguments are built here, never taken from the model.</summary>
    bool OpenWith(string applicationLaunchTarget, string path);
}

public sealed record ProcessUsage(string Name, int Instances, double CpuPercent, long MemoryBytes, double? UptimeMinutes);

public interface IProcessSampler
{
    IReadOnlyList<ProcessUsage> Sample(TimeSpan window, CancellationToken cancellationToken);
}

/// <summary>Sends a file or image to the owner on the channel the command came from (Telegram). Absent on the local console.</summary>
public interface IOwnerDelivery
{
    bool CanDeliver { get; }

    /// <summary>The largest file the channel accepts, in bytes.</summary>
    long MaxFileBytes { get; }

    Task<bool> SendFileAsync(string path, string caption, CancellationToken cancellationToken);

    Task<bool> SendPhotoAsync(string path, string caption, CancellationToken cancellationToken);
}

/// <summary>The operating-system side of computer control, bundled so tests can replace any part.</summary>
public sealed class ComputerPlatform
{
    public required IRecycleBin RecycleBin { get; init; }

    public required IVolumeInfo Volumes { get; init; }

    public required IScreenCapture Capture { get; init; }

    public required IShellOpener Shell { get; init; }

    public required IProcessSampler Processes { get; init; }
}

/// <summary>One long operation in flight: what it is, how far it is, and the means to cancel it.</summary>
public sealed class OperationProgress
{
    private long _doneBytes;
    private int _doneItems;
    private int _finished;

    internal OperationProgress(string id, string verb, long totalBytes, int totalItems, CancellationTokenSource cancel, ProgressBoard board)
    {
        Id = id;
        Verb = verb;
        TotalBytes = totalBytes;
        TotalItems = totalItems;
        Cancellation = cancel;
        Board = board;
    }

    public string Id { get; }

    /// <summary>The command this operation runs for, or null. Lets a view attach the progress to its own command.</summary>
    public string? CommandId { get; } = CommandScope.Current;

    public string Verb { get; }

    public long TotalBytes { get; }

    public int TotalItems { get; }

    public long DoneBytes => Interlocked.Read(ref _doneBytes);

    public int DoneItems => Volatile.Read(ref _doneItems);

    public bool IsFinished => Volatile.Read(ref _finished) == 1;

    public CancellationTokenSource Cancellation { get; }

    private ProgressBoard Board { get; }

    public void AddBytes(long bytes) => Interlocked.Add(ref _doneBytes, bytes);

    public void ItemDone() => Interlocked.Increment(ref _doneItems);

    public void Finish()
    {
        if (Interlocked.Exchange(ref _finished, 1) == 0)
        {
            Board.Remove(Id);
        }
    }

    public int Percent => TotalBytes > 0 ? (int)Math.Min(99, DoneBytes * 100 / TotalBytes) : (TotalItems > 0 ? Math.Min(99, DoneItems * 100 / TotalItems) : 0);

    /// <summary>A natural one-line status, for example "نسخ 62% — 8.1 GB من 13 GB".</summary>
    public string Text => TotalBytes > 0
        ? $"{Verb} {Percent}% — {Format.Bytes(DoneBytes)} من {Format.Bytes(TotalBytes)}"
        : $"{Verb} {DoneItems} من {TotalItems}";
}

/// <summary>The long operations running right now. A status question reads it; nothing in it changes anything.</summary>
public sealed class ProgressBoard
{
    private readonly ConcurrentDictionary<string, OperationProgress> _active = new(StringComparer.Ordinal);
    private int _sequence;

    public OperationProgress Start(string verb, long totalBytes, int totalItems, CancellationToken parent)
    {
        var id = "op-" + Interlocked.Increment(ref _sequence);
        var progress = new OperationProgress(id, verb, totalBytes, totalItems, CancellationTokenSource.CreateLinkedTokenSource(parent), this);
        _active[id] = progress;
        return progress;
    }

    public IReadOnlyList<OperationProgress> Active() => [.. _active.Values.OrderBy(p => p.Id, StringComparer.Ordinal)];

    public bool Cancel(string id)
    {
        if (_active.TryGetValue(id, out var progress))
        {
            progress.Cancellation.Cancel();
            return true;
        }

        return false;
    }

    internal void Remove(string id) => _active.TryRemove(id, out _);
}

/// <summary>What each protected computer action really did, handed from the runtime to the bridge that answers the owner.</summary>
public sealed class ComputerResults
{
    private const int MaxKept = 200;
    private readonly ConcurrentDictionary<string, ComputerOutcome> _byOperation = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();

    public void Put(string operationId, ComputerOutcome outcome)
    {
        _byOperation[operationId] = outcome;
        _order.Enqueue(operationId);
        while (_order.Count > MaxKept && _order.TryDequeue(out var old))
        {
            _byOperation.TryRemove(old, out _);
        }
    }

    public ComputerOutcome? Take(string operationId) => _byOperation.TryRemove(operationId, out var outcome) ? outcome : null;
}

/// <summary>
/// Remembers what JARVIS itself did that later steps may rely on: text files it created (so it can rewrite its own scratch files without
/// asking) and items it sent to the Recycle Bin (so it can restore its own recent delete without asking).
/// </summary>
public sealed class OwnWorkLedger
{
    private const int MaxKept = 500;
    private readonly object _gate = new();
    private readonly List<string> _created = [];
    private readonly List<string> _recycled = [];

    public void Created(string path) => Add(_created, path);

    public bool IsCreated(string path)
    {
        lock (_gate)
        {
            return _created.Contains(path, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Recycled(string originalPath) => Add(_recycled, originalPath);

    public bool IsRecycled(string originalPath)
    {
        lock (_gate)
        {
            return _recycled.Contains(originalPath, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Restored(string originalPath)
    {
        lock (_gate)
        {
            _recycled.RemoveAll(p => string.Equals(p, originalPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void Add(List<string> list, string path)
    {
        lock (_gate)
        {
            list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            list.Add(path);
            if (list.Count > MaxKept)
            {
                list.RemoveAt(0);
            }
        }
    }
}
