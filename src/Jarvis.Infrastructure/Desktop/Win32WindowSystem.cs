using System.Runtime.InteropServices;
using System.Text;

namespace Jarvis.Infrastructure.Desktop;

/// <summary>
/// Window enumeration and the few window operations JARVIS uses, through plain Win32. It posts the normal close message and never
/// terminates anything, and it injects no keyboard or mouse input. Handles stay inside this class and <see cref="DesktopControl"/>.
/// </summary>
public sealed class Win32WindowSystem : IWindowSystem
{
    private const int SwMaximize = 3;
    private const int SwMinimize = 6;
    private const int SwRestore = 9;
    private const uint WmClose = 0x0010;
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x80;
    private const uint GwOwner = 4;
    private const int DwmaCloaked = 14;

    private delegate bool EnumProc(IntPtr handle, IntPtr parameter);

    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc callback, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr handle, StringBuilder text, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr handle, StringBuilder text, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr handle, out Rect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attachThread, uint toThread, bool attach);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr handle, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr handle, uint command);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out int value, int size);

    public IReadOnlyList<NativeWindow> Enumerate()
    {
        var found = new List<NativeWindow>();
        EnumWindows(
            (handle, _) =>
            {
                try
                {
                    found.Add(Describe(handle));
                }
                catch (Exception failure) when (failure is ExternalException or InvalidOperationException)
                {
                    // A window that vanished while being read is simply not listed.
                }

                return true;
            },
            IntPtr.Zero);
        return found;
    }

    public long Foreground() => GetForegroundWindow().ToInt64();

    public bool Exists(long handle) => IsWindow(new IntPtr(handle));

    public bool Focus(long handle)
    {
        var window = new IntPtr(handle);
        if (!IsWindow(window))
        {
            return false;
        }

        if (IsIconic(window))
        {
            ShowWindow(window, SwRestore);
        }

        var foreground = GetForegroundWindow();
        var foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
        var current = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != current && AttachThreadInput(current, foregroundThread, true);
        try
        {
            BringWindowToTop(window);
            SetForegroundWindow(window);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(current, foregroundThread, false);
            }
        }

        return Wait(() => GetForegroundWindow() == window);
    }

    public bool Minimize(long handle)
    {
        var window = new IntPtr(handle);
        ShowWindow(window, SwMinimize);
        return Wait(() => IsIconic(window));
    }

    public bool Maximize(long handle)
    {
        var window = new IntPtr(handle);
        if (IsIconic(window))
        {
            ShowWindow(window, SwRestore);
        }

        ShowWindow(window, SwMaximize);
        return Wait(() => IsZoomed(window));
    }

    public bool Restore(long handle)
    {
        var window = new IntPtr(handle);
        ShowWindow(window, SwRestore);
        return Wait(() => !IsIconic(window) && !IsZoomed(window));
    }

    public bool RequestClose(long handle) => PostMessageW(new IntPtr(handle), WmClose, IntPtr.Zero, IntPtr.Zero);

    private static NativeWindow Describe(IntPtr handle)
    {
        var title = new StringBuilder(256);
        GetWindowTextW(handle, title, title.Capacity);
        var className = new StringBuilder(128);
        GetClassNameW(handle, className, className.Capacity);
        GetWindowThreadProcessId(handle, out var pid);
        GetWindowRect(handle, out var rect);
        var cloaked = DwmGetWindowAttribute(handle, DwmaCloaked, out var cloakedValue, sizeof(int)) == 0 && cloakedValue != 0;
        var toolWindow = (GetWindowLongPtr(handle, GwlExStyle).ToInt64() & WsExToolWindow) != 0;
        var state = IsIconic(handle) ? WindowState.Minimized : IsZoomed(handle) ? WindowState.Maximized : WindowState.Normal;
        return new NativeWindow(
            handle.ToInt64(), (int)pid, title.ToString(), className.ToString(), IsWindowVisible(handle), cloaked, toolWindow,
            GetWindow(handle, GwOwner) != IntPtr.Zero, rect.Right - rect.Left, rect.Bottom - rect.Top, state);
    }

    private static bool Wait(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return condition();
    }
}
