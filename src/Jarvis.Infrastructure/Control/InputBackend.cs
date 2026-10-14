using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Jarvis.Infrastructure.Control;

/// <summary>What the input fallback needs from Windows. A seam so the safety rules are tested without moving a real mouse.</summary>
public interface IInputDriver
{
    long ForegroundWindow();

    /// <summary>The window's bounds on screen, or null if it is gone.</summary>
    (int Left, int Top, int Width, int Height)? Bounds(long window);

    /// <summary>
    /// True if the focused control sits inside the given window (same process, or inside it for a hosted app) and is not a password
    /// field; false if it is a password field, belongs elsewhere, or that cannot be established.
    /// </summary>
    bool FocusIsSafeText(int processId, long window);

    void Click(int screenX, int screenY, bool right);

    void TypeCharacter(char character);

    void Key(string key);
}

/// <summary>
/// The safe keyboard and mouse fallback, for the rare control that UI Automation cannot operate. It acts only on the window the owner
/// approved, only while that exact window is in front, only inside its bounds, and stops the moment the foreground changes. It types
/// nowhere near a password field, installs no hook, records nothing and has no macro: one click, one text or one key per action.
/// </summary>
public sealed class InputBackend(ControlSuite suite, IInputDriver? driver = null) : IControlBackend
{
    private readonly IInputDriver _driver = driver ?? new WindowsInputDriver();

    public ControlDomain Domain => ControlDomain.Input;

    public Task<ControlRead> ReadAsync(string view, IReadOnlyList<string> args, CancellationToken cancellationToken) =>
        Task.FromResult(ControlRead.Fail("The input fallback has no views."));

    public Task<ControlResult> ExecuteAsync(ControlAction action, CancellationToken cancellationToken) => Task.Run(() => Run(action, cancellationToken), cancellationToken);

    private ControlResult Run(ControlAction action, CancellationToken cancellationToken)
    {
        var window = suite.Desktop.WindowById(action.Argument(0));
        if (window is null)
        {
            return ControlResult.Fail("That window is gone.");
        }

        if (ControlPolicy.IsBlockedInputTarget(window))
        {
            return ControlResult.Fail("JARVIS will not send input to that window.");
        }

        if (_driver.ForegroundWindow() != window.Handle)
        {
            return ControlResult.Fail("That window is not in front, so nothing was sent. Bring it to the front first.");
        }

        switch (action.Operation)
        {
            case "click":
                {
                    if (_driver.Bounds(window.Handle) is not { } bounds)
                    {
                        return ControlResult.Fail("That window is gone.");
                    }

                    if (!int.TryParse(action.Argument(1), out var x) || !int.TryParse(action.Argument(2), out var y)
                        || x < 0 || y < 0 || x >= bounds.Width || y >= bounds.Height)
                    {
                        return ControlResult.Fail("That position is outside the window, so nothing was clicked.");
                    }

                    // The last check happens right before the input, not earlier.
                    if (_driver.ForegroundWindow() != window.Handle)
                    {
                        return ControlResult.Fail("The window lost focus, so nothing was clicked.");
                    }

                    _driver.Click(bounds.Left + x, bounds.Top + y, action.Argument(3) == "right");
                    return ControlResult.Ok("Clicked inside the window.");
                }

            case "type":
            case "type_key":
                {
                    if (action.Operation == "type_key" && !ControlPolicy.AllowedKeys.Contains(action.Argument(2)))
                    {
                        return ControlResult.Fail("That key is not supported.");
                    }

                    if (!_driver.FocusIsSafeText(window.Pid, window.Handle))
                    {
                        return ControlResult.Fail("The focused field is a password field or could not be verified, so nothing was typed.");
                    }

                    if (suite.Refs.Held(action.Argument(1)) is not { } text)
                    {
                        return ControlResult.Fail("The text has expired; ask again.");
                    }

                    var typed = 0;
                    foreach (var character in text)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (typed % 8 == 0 && _driver.ForegroundWindow() != window.Handle)
                        {
                            return typed == 0
                                ? ControlResult.Fail("The window lost focus, so nothing was typed.")
                                : ControlResult.Maybe($"The window lost focus after {typed} characters; the text was only partly typed.");
                        }

                        _driver.TypeCharacter(character);
                        typed++;
                    }

                    if (action.Operation == "type_key")
                    {
                        // The key goes only to the same window, still in front, with the same safety check as the typing.
                        if (_driver.ForegroundWindow() != window.Handle || !_driver.FocusIsSafeText(window.Pid, window.Handle))
                        {
                            return ControlResult.Maybe($"Typed {typed} characters, but the window lost focus before {action.Argument(2)} was pressed.");
                        }

                        _driver.Key(action.Argument(2));
                        return ControlResult.Ok($"Typed {typed} characters and pressed {action.Argument(2)}.");
                    }

                    return ControlResult.Ok($"Typed {typed} characters.");
                }

            case "key":
                if (!ControlPolicy.AllowedKeys.Contains(action.Argument(1)))
                {
                    return ControlResult.Fail("That key is not supported.");
                }

                if (!_driver.FocusIsSafeText(window.Pid, window.Handle) && action.Argument(1) is "Enter" or "Backspace" or "Delete")
                {
                    return ControlResult.Fail("The focused field could not be verified, so nothing was pressed.");
                }

                _driver.Key(action.Argument(1));
                return ControlResult.Ok($"Pressed {action.Argument(1)}.");

            default:
                return ControlResult.Fail("Unsupported input action.");
        }
    }
}

/// <summary>The real driver: SendInput for the mouse and keyboard, UI Automation for the focus check.</summary>
public sealed class WindowsInputDriver : IInputDriver
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseLeftDown = 0x2;
    private const uint MouseLeftUp = 0x4;
    private const uint MouseRightDown = 0x8;
    private const uint MouseRightUp = 0x10;
    private const uint KeyUp = 0x2;
    private const uint KeyUnicode = 0x4;

    public long ForegroundWindow() => GetForegroundWindow().ToInt64();

    public (int Left, int Top, int Width, int Height)? Bounds(long window) =>
        GetWindowRect(new IntPtr(window), out var rect) ? (rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top) : null;

    public bool FocusIsSafeText(int processId, long window)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null || focused.Current.IsPassword)
            {
                return false;
            }

            if (focused.Current.ProcessId == processId)
            {
                return true;
            }

            // A hosted app (the frame is owned by another process) is accepted only if the focus is inside this very window.
            var walker = TreeWalker.ControlViewWalker;
            var node = walker.GetParent(focused);
            for (var depth = 0; node is not null && depth < 40; depth++)
            {
                if (node.Current.NativeWindowHandle == window)
                {
                    return true;
                }

                node = walker.GetParent(node);
            }

            return false;
        }
        catch (Exception failure) when (failure is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return false;
        }
    }

    public void Click(int screenX, int screenY, bool right)
    {
        SetCursorPos(screenX, screenY);
        var down = right ? MouseRightDown : MouseLeftDown;
        var up = right ? MouseRightUp : MouseLeftUp;
        Send([MouseInput(down), MouseInput(up)]);
    }

    public void TypeCharacter(char character) =>
        Send([KeyInput(0, character, KeyUnicode), KeyInput(0, character, KeyUnicode | KeyUp)]);

    public void Key(string key)
    {
        var code = key switch
        {
            "Enter" => 0x0D,
            "Tab" => 0x09,
            "Escape" => 0x1B,
            "Up" => 0x26,
            "Down" => 0x28,
            "Left" => 0x25,
            "Right" => 0x27,
            "PageUp" => 0x21,
            "PageDown" => 0x22,
            "Home" => 0x24,
            "End" => 0x23,
            "Backspace" => 0x08,
            "Delete" => 0x2E,
            "Space" => 0x20,
            _ => 0,
        };
        if (code != 0)
        {
            Send([KeyInput((ushort)code, '\0', 0), KeyInput((ushort)code, '\0', KeyUp)]);
        }
    }

    private static Input MouseInput(uint flags) => new() { Type = InputMouse, Union = new InputUnion { Mouse = new MouseInputData { Flags = flags } } };

    private static Input KeyInput(ushort virtualKey, char scan, uint flags) =>
        new() { Type = InputKeyboard, Union = new InputUnion { Keyboard = new KeyboardInputData { VirtualKey = virtualKey, Scan = scan, Flags = flags } } };

    private static void Send(Input[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInputData
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInputData
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInputData Mouse;

        [FieldOffset(0)]
        public KeyboardInputData Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
