namespace Jarvis.Infrastructure.Desktop;

public enum WindowState
{
    Normal,
    Minimized,
    Maximized,
}

/// <summary>A top-level window exactly as the operating system reports it. The native handle never leaves Infrastructure.</summary>
public sealed record NativeWindow(
    long Handle, int Pid, string Title, string ClassName, bool Visible, bool Cloaked, bool ToolWindow, bool HasOwner, int Width, int Height, WindowState State);

/// <summary>The native window operations JARVIS uses. Real Win32 in production; a fake in tests.</summary>
public interface IWindowSystem
{
    IReadOnlyList<NativeWindow> Enumerate();

    long Foreground();

    bool Exists(long handle);

    /// <summary>Restores the window if minimized and brings it to the foreground. True only if it is now the foreground window.</summary>
    bool Focus(long handle);

    bool Minimize(long handle);

    bool Maximize(long handle);

    bool Restore(long handle);

    /// <summary>Asks the window to close the way its close button does (WM_CLOSE). The application decides; nothing is forced.</summary>
    bool RequestClose(long handle);
}

/// <summary>A window as JARVIS exposes it: an opaque id, never a native handle or process id, and never a restricted surface.</summary>
public sealed record WindowInfo(
    string Id, long Handle, int Pid, string ProcessName, string Application, string? ApplicationId, string Title, WindowState State, bool Active);

[Flags]
public enum UiPatterns
{
    None = 0,
    Invoke = 1,
    Toggle = 2,
    SelectionItem = 4,
    ExpandCollapse = 8,
    Value = 16,

    /// <summary>The element is a scrollable view; <see cref="ScrollVertical"/> / <see cref="ScrollHorizontal"/> say in which directions.</summary>
    Scroll = 32,
    ScrollVertical = 64,
    ScrollHorizontal = 128,

    /// <summary>The element can be brought into view inside its scrollable container.</summary>
    ScrollItem = 256,

    /// <summary>The element holds a number between a minimum and a maximum (a slider).</summary>
    RangeValue = 512,
}

/// <summary>What a range control reports about itself.</summary>
public sealed record RangeInfo(double Minimum, double Maximum, double Current, bool ReadOnly)
{
    public int Percent => Maximum > Minimum ? (int)Math.Round((Current - Minimum) / (Maximum - Minimum) * 100, MidpointRounding.AwayFromZero) : 0;

    /// <summary>The absolute value that a percentage of this range means, always inside the range.</summary>
    public double AtPercent(int percent) => Minimum + (Maximum - Minimum) * Math.Clamp(percent, 0, 100) / 100.0;
}

public enum UiOperation
{
    Invoke,
    Toggle,
    Select,
    ExpandCollapse,
    SetText,

    /// <summary>Scroll a view; the payload is "up|down|left|right:small|large".</summary>
    Scroll,

    /// <summary>Bring the element into view inside its scrollable container.</summary>
    ScrollIntoView,

    /// <summary>Set a range control; the payload is a whole percentage (0-100) of its live range.</summary>
    SetRange,
}

public enum UiOutcome
{
    Done,
    NotAvailable,
    Failed,
}

/// <summary>An accessible element as the automation layer reports it. <see cref="Key"/> locates it again inside the same window only.</summary>
public sealed record RawUiElement(
    string Key, string Name, string ControlType, string AutomationId, bool Enabled, bool Offscreen, bool IsPassword, bool IsReadOnly, UiPatterns Patterns, string Context, RangeInfo? Range = null);

/// <summary>Accessible-element access (UI Automation in production, a fake in tests). It never uses screen coordinates.</summary>
public interface IUiAutomation
{
    IReadOnlyList<RawUiElement> Describe(long handle, int maxNodes);

    /// <summary>Performs one pattern operation on the element at the key, but only if it still looks exactly like <paramref name="expected"/>.</summary>
    UiOutcome Perform(long handle, RawUiElement expected, UiOperation operation, string? text);
}

public sealed record UiElementInfo(
    string Id, string WindowId, string Name, string ControlType, string AutomationId, bool Enabled, bool Offscreen, bool IsPassword,
    bool IsReadOnly, UiPatterns Patterns, string Context, string Key, RangeInfo? Range = null)
{
    public RawUiElement ToRaw() => new(Key, Name, ControlType, AutomationId, Enabled, Offscreen, IsPassword, IsReadOnly, Patterns, Context, Range);

    /// <summary>The one pattern operation JARVIS would use for this element, or null if it supports none of the supported patterns.</summary>
    public UiOperation? PrimaryOperation =>
        Patterns.HasFlag(UiPatterns.Invoke) ? UiOperation.Invoke
        : Patterns.HasFlag(UiPatterns.Toggle) ? UiOperation.Toggle
        : Patterns.HasFlag(UiPatterns.SelectionItem) ? UiOperation.Select
        : Patterns.HasFlag(UiPatterns.ExpandCollapse) ? UiOperation.ExpandCollapse
        : null;
}

public enum ActionClass
{
    /// <summary>Never done by JARVIS.</summary>
    Deny,

    /// <summary>Runs without a tap, still through Policy, Audit and the runtime.</summary>
    LowRisk,

    /// <summary>Needs the owner's approval of exactly this action.</summary>
    ApprovalRequired,
}

public abstract record WindowResolution
{
    private WindowResolution()
    {
    }

    public sealed record Unique(WindowInfo Window) : WindowResolution;

    public sealed record AmbiguousWindows(IReadOnlyList<WindowInfo> Windows) : WindowResolution;

    public sealed record AmbiguousApplications(IReadOnlyList<string> Names) : WindowResolution;

    public sealed record NotFound(string Message) : WindowResolution;

    public sealed record Restricted : WindowResolution;
}

public abstract record ElementResolution
{
    private ElementResolution()
    {
    }

    public sealed record Found(WindowInfo Window, UiElementInfo Element) : ElementResolution;

    /// <summary>The window is still there but the element is not (or is no longer the same element).</summary>
    public sealed record Stale : ElementResolution;

    public sealed record WindowGone : ElementResolution;
}

public enum ElementPurpose
{
    /// <summary>A control to press, toggle, select or expand.</summary>
    Operate,

    /// <summary>A field to type into.</summary>
    Text,

    /// <summary>A scrollable view.</summary>
    Scroll,

    /// <summary>An element that can be scrolled into view.</summary>
    ScrollIntoView,

    /// <summary>A slider-like control.</summary>
    Range,
}

/// <summary>The result of finding one control from an id or from a name inside a window. It never guesses between several controls.</summary>
public abstract record ElementLookup
{
    private ElementLookup()
    {
    }

    public sealed record Found(WindowInfo Window, UiElementInfo Element) : ElementLookup;

    public sealed record Ambiguous(WindowInfo Window, IReadOnlyList<UiElementInfo> Candidates) : ElementLookup;

    public sealed record NotFound(string Message) : ElementLookup;

    /// <summary>The window itself could not be settled (none, several, restricted); the resolution says why.</summary>
    public sealed record WindowProblem(WindowResolution Resolution) : ElementLookup;
}

public enum DesktopOutcome
{
    Done,

    /// <summary>The window or element no longer exists or no longer matches.</summary>
    TargetGone,

    NotPermitted,

    /// <summary>The control exists but cannot be operated that way right now.</summary>
    NotAvailable,

    /// <summary>A close was requested and the application stayed open (for example it is asking to save). Nothing was forced.</summary>
    StillOpen,

    Failed,
}
