using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

internal sealed class FakeWindowSystem : IWindowSystem
{
    public readonly List<NativeWindow> Windows = [];
    public readonly List<string> Log = [];
    public long ForegroundHandle;
    public bool CloseWorks = true;
    public bool FocusWorks = true;

    /// <summary>Makes each window operation take this long, and records how many overlapped (overall and on one window).</summary>
    public int OperationDelayMs;

    private readonly Dictionary<long, int> _activeByWindow = [];
    private int _activeAll;
    public int MaxOverlapAll;
    public int MaxOverlapSameWindow;

    private bool Track(long handle, Func<bool> operation)
    {
        int sameWindow, all;
        lock (_activeByWindow)
        {
            _activeByWindow[handle] = sameWindow = _activeByWindow.GetValueOrDefault(handle) + 1;
            all = ++_activeAll;
            MaxOverlapAll = Math.Max(MaxOverlapAll, all);
            MaxOverlapSameWindow = Math.Max(MaxOverlapSameWindow, sameWindow);
        }

        try
        {
            if (OperationDelayMs > 0)
            {
                Thread.Sleep(OperationDelayMs);
            }

            return operation();
        }
        finally
        {
            lock (_activeByWindow)
            {
                _activeByWindow[handle]--;
                _activeAll--;
            }
        }
    }

    public IReadOnlyList<NativeWindow> Enumerate() => [.. Windows];

    public long Foreground() => ForegroundHandle;

    public bool Exists(long handle) => Windows.Any(w => w.Handle == handle);

    public bool Focus(long handle)
    {
        Log.Add($"focus {handle}");
        if (!FocusWorks || !Exists(handle))
        {
            return false;
        }

        SetState(handle, WindowState.Normal, onlyIfMinimized: true);
        ForegroundHandle = handle;
        return true;
    }

    public bool Minimize(long handle)
    {
        lock (Log) { Log.Add($"minimize {handle}"); }
        return Track(handle, () => SetState(handle, WindowState.Minimized));
    }

    public bool Maximize(long handle)
    {
        lock (Log) { Log.Add($"maximize {handle}"); }
        return Track(handle, () => SetState(handle, WindowState.Maximized));
    }

    public bool Restore(long handle)
    {
        lock (Log) { Log.Add($"restore {handle}"); }
        return Track(handle, () => SetState(handle, WindowState.Normal));
    }

    public bool RequestClose(long handle)
    {
        Log.Add($"close {handle}");
        if (CloseWorks)
        {
            Windows.RemoveAll(w => w.Handle == handle);
        }

        return Exists(handle) || CloseWorks;
    }

    private bool SetState(long handle, WindowState state, bool onlyIfMinimized = false)
    {
        var index = Windows.FindIndex(w => w.Handle == handle);
        if (index < 0)
        {
            return false;
        }

        if (!onlyIfMinimized || Windows[index].State == WindowState.Minimized)
        {
            Windows[index] = Windows[index] with { State = state };
        }

        return true;
    }
}

internal sealed class FakeUi : IUiAutomation
{
    public readonly Dictionary<long, List<RawUiElement>> Trees = [];
    public readonly List<string> Actions = [];
    public int DescribeCalls;

    /// <summary>Windows whose reads block until <see cref="Release"/> is set, like a toolkit that answers UI Automation extremely slowly.</summary>
    public readonly HashSet<long> Slow = [];

    public readonly ManualResetEventSlim Release = new(false);

    /// <summary>Windows that expose only their first element for the first N reads, like Electron or Chromium before accessibility is switched on.</summary>
    public readonly Dictionary<long, int> SparseReads = [];
    private readonly Dictionary<long, int> _reads = [];
    private int _inFlight;
    private int _maxInFlight;

    public int InFlight => Volatile.Read(ref _inFlight);

    public int MaxInFlight => Volatile.Read(ref _maxInFlight);

    public IReadOnlyList<RawUiElement> Describe(long handle, int maxNodes)
    {
        Interlocked.Increment(ref DescribeCalls);
        if (Slow.Contains(handle))
        {
            var now = Interlocked.Increment(ref _inFlight);
            InterlockedMax(ref _maxInFlight, now);
            try
            {
                Release.Wait();
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        if (Trees.TryGetValue(handle, out var tree))
        {
            var seen = _reads[handle] = _reads.GetValueOrDefault(handle) + 1;
            return SparseReads.TryGetValue(handle, out var sparse) && seen <= sparse ? [.. tree.Take(1)] : [.. tree.Take(maxNodes)];
        }

        return [];
    }

    public UiOutcome Perform(long handle, RawUiElement expected, UiOperation operation, string? text)
    {
        // Like the real backend: the element must still be exactly what was expected, or nothing is done.
        if (!Trees.TryGetValue(handle, out var tree)
            || tree.FirstOrDefault(e => e.Key == expected.Key) is not { } actual
            || actual.Name != expected.Name || actual.ControlType != expected.ControlType || actual.AutomationId != expected.AutomationId || !actual.Enabled)
        {
            return UiOutcome.NotAvailable;
        }

        // The new operations need the matching pattern, like the real backend.
        var supported = operation switch
        {
            UiOperation.Scroll => actual.Patterns.HasFlag(UiPatterns.Scroll)
                && (text?.StartsWith("left", StringComparison.Ordinal) == true || text?.StartsWith("right", StringComparison.Ordinal) == true
                    ? actual.Patterns.HasFlag(UiPatterns.ScrollHorizontal)
                    : actual.Patterns.HasFlag(UiPatterns.ScrollVertical)),
            UiOperation.ScrollIntoView => actual.Patterns.HasFlag(UiPatterns.ScrollItem),
            UiOperation.SetRange => actual.Range is { ReadOnly: false } && int.TryParse(text, out var percent) && percent is >= 0 and <= 100,
            _ => true,
        };
        if (!supported)
        {
            return UiOutcome.NotAvailable;
        }

        Actions.Add($"{operation} {expected.Name}{(text is null ? string.Empty : " = " + text)}");
        return UiOutcome.Done;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}

internal sealed class DesktopRig
{
    public readonly FakeWindowSystem Windows = new();
    public readonly FakeUi Ui = new();
    public readonly RecordingProcesses Processes = new();
    public readonly TestTime Time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    public readonly ApplicationCatalog Catalog = TestApps.Create();
    public readonly DesktopControl Desktop;
    private int _nextPid = 1000;

    public DesktopRig(int ownPid = 999, TimeSpan? elementCacheLifetime = null, TimeSpan? readLimit = null, TimeSpan? coolDown = null, int maxStuckReads = 3, TimeSpan? warmUp = null)
    {
        Desktop = new DesktopControl(
            Windows, Ui, Processes, Catalog, ownPid, Time, warmUp ?? TimeSpan.Zero, elementCacheLifetime ?? TimeSpan.Zero, readLimit, coolDown, maxStuckReads);
    }

    /// <summary>Adds a dialog that belongs to the process of <paramref name="owner"/> (an owned window, never listed as an application window).</summary>
    public NativeWindow AddDialog(NativeWindow owner, string title)
    {
        var dialog = new NativeWindow(owner.Handle + 100_000, owner.Pid, title, "#32770", true, false, false, true, 300, 200, WindowState.Normal);
        Windows.Windows.Add(dialog);
        return dialog;
    }

    /// <summary>Adds a visible top-level window owned by a new process with the given executable name.</summary>
    public NativeWindow Add(string title, string process, string className = "Chrome_WidgetWin_1", WindowState state = WindowState.Normal, int? pid = null)
    {
        var id = pid ?? _nextPid++;
        var handle = 5000 + Windows.Windows.Count + 1 + id;
        var window = new NativeWindow(handle, id, title, className, true, false, false, false, 800, 600, state);
        if (Processes.Processes.All(p => p.Pid != id))
        {
            Processes.Processes.Add(new ProcessInfo(process, id, 1_000_000, 1));
        }

        Windows.Windows.Add(window);
        return window;
    }

    public void Tree(NativeWindow window, params RawUiElement[] elements) => Ui.Trees[window.Handle] = [.. elements];

    public static RawUiElement Element(
        string key, string name, string type = "Button", UiPatterns patterns = UiPatterns.Invoke, string automationId = "", bool enabled = true,
        bool offscreen = false, bool password = false, bool readOnly = false, string context = "", RangeInfo? range = null) =>
        new(key, name, type, automationId, enabled, offscreen, password, readOnly, patterns, context, range);
}
