using System.Runtime.InteropServices;

namespace Jarvis.Infrastructure.Control;

/// <summary>
/// Display control through the documented Windows display settings functions: read each display (primary, resolution, refresh rate,
/// orientation, scaling, position) and change one of them. A mode is tested with Windows first and nothing is applied if Windows
/// says it is not supported; after a change the result is read back and the previous mode is restored if it did not hold. It does not
/// touch GPU drivers or vendor control panels.
/// </summary>
public sealed class DisplayBackend(ControlRefs refs) : IControlBackend
{
    private const int CurrentSettings = -1;
    private const uint DmPosition = 0x20;
    private const uint DmOrientation = 0x80;
    private const uint DmWidth = 0x80000;
    private const uint DmHeight = 0x100000;
    private const uint DmFrequency = 0x400000;
    private const uint CdsUpdateRegistry = 0x1;
    private const uint CdsTest = 0x2;
    private const uint CdsSetPrimary = 0x10;
    private const uint CdsNoReset = 0x10000000;

    public ControlDomain Domain => ControlDomain.Display;

    public Task<ControlRead> ReadAsync(string view, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        if (view != "displays")
        {
            return Task.FromResult(ControlRead.Fail("Unknown display view."));
        }

        return Task.Run(() =>
        {
            var displays = Displays().Select(d => new
            {
                id = refs.Issue("d", d.Device),
                name = d.Friendly,
                primary = d.Primary,
                width = d.Mode.dmPelsWidth,
                height = d.Mode.dmPelsHeight,
                refreshHz = d.Mode.dmDisplayFrequency,
                orientation = OrientationName(d.Mode.dmDisplayOrientation),
                scalingPercent = d.Scaling,
                x = d.Mode.dmPositionX,
                y = d.Mode.dmPositionY,
                modes = Modes(d.Device),
            }).ToList();
            return ControlRead.Ok(new { count = displays.Count, displays });
        }, cancellationToken);
    }

    private sealed record DisplayInfo(string Device, string Friendly, bool Primary, DevMode Mode, int? Scaling);

    private static string OrientationName(uint value) => value switch
    {
        1 => "portrait",
        2 => "landscape-flipped",
        3 => "portrait-flipped",
        _ => "landscape",
    };

    private static List<DisplayInfo> Displays()
    {
        var scales = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref Rect _, IntPtr _) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfo(monitor, ref info) && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0)
            {
                scales[info.Device] = (int)Math.Round(dpiX / 96.0 * 100);
            }

            return true;
        }, IntPtr.Zero);

        var list = new List<DisplayInfo>();
        for (uint i = 0; ; i++)
        {
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(null, i, ref device, 0))
            {
                break;
            }

            if ((device.StateFlags & 0x1) == 0)
            {
                continue;
            }

            var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
            if (!EnumDisplaySettingsEx(device.DeviceName, CurrentSettings, ref mode, 0))
            {
                continue;
            }

            list.Add(new DisplayInfo(
                device.DeviceName, device.DeviceString, (device.StateFlags & 0x4) != 0, mode, scales.TryGetValue(device.DeviceName, out var scale) ? scale : null));
        }

        return list;
    }

    private static List<string> Modes(string device)
    {
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        for (var i = 0; EnumDisplaySettingsEx(device, i, ref mode, 0) && seen.Count < 80; i++)
        {
            if (mode.dmBitsPerPel >= 24)
            {
                seen.Add($"{mode.dmPelsWidth}x{mode.dmPelsHeight}@{mode.dmDisplayFrequency}");
            }
        }

        return [.. seen.OrderByDescending(s => int.Parse(s[..s.IndexOf('x')], System.Globalization.CultureInfo.InvariantCulture)).Take(24)];
    }

    public Task<ControlResult> ExecuteAsync(ControlAction action, CancellationToken cancellationToken) => Task.Run(() => Run(action), cancellationToken);

    private ControlResult Run(ControlAction action)
    {
        if (action.Operation == "set_topology")
        {
            var flags = action.Argument(0) switch
            {
                "duplicate" => 0x2u,
                "extend" => 0x4u,
                _ => 0u,
            };
            if (flags == 0)
            {
                return ControlResult.Fail("Choose duplicate or extend.");
            }

            var code = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, flags | 0x80);
            return code == 0 ? ControlResult.Ok($"The displays are now set to {action.Argument(0)}.") : ControlResult.Fail("Windows refused that display arrangement.");
        }

        var device = refs.Resolve(action.Argument(0), "d");
        var current = Displays().FirstOrDefault(d => d.Device == device);
        if (device is null || current is null)
        {
            return ControlResult.Fail("That display isn't available right now.");
        }

        if (action.Operation == "set_primary")
        {
            return SetPrimary(current);
        }

        var target = current.Mode;
        switch (action.Operation)
        {
            case "set_resolution":
                if (!uint.TryParse(action.Argument(1), out var width) || !uint.TryParse(action.Argument(2), out var height) || width is < 640 or > 16_384 || height is < 480 or > 16_384)
                {
                    return ControlResult.Fail("That is not a valid resolution.");
                }

                target.dmPelsWidth = width;
                target.dmPelsHeight = height;
                target.dmFields = DmWidth | DmHeight;
                break;
            case "set_refresh":
                if (!uint.TryParse(action.Argument(1), out var hz) || hz is < 24 or > 500)
                {
                    return ControlResult.Fail("That is not a valid refresh rate.");
                }

                target.dmDisplayFrequency = hz;
                target.dmFields = DmFrequency;
                break;
            case "set_orientation":
                {
                    var wanted = action.Argument(1) switch
                    {
                        "landscape" => 0u,
                        "portrait" => 1u,
                        "landscape-flipped" => 2u,
                        "portrait-flipped" => 3u,
                        _ => uint.MaxValue,
                    };
                    if (wanted == uint.MaxValue)
                    {
                        return ControlResult.Fail("That is not a valid orientation.");
                    }

                    if (((wanted ^ current.Mode.dmDisplayOrientation) & 1) != 0)
                    {
                        (target.dmPelsWidth, target.dmPelsHeight) = (target.dmPelsHeight, target.dmPelsWidth);
                    }

                    target.dmDisplayOrientation = wanted;
                    target.dmFields = DmOrientation | DmWidth | DmHeight;
                    break;
                }

            default:
                return ControlResult.Fail("Unsupported display action.");
        }

        // Windows validates the mode first; if it says no, nothing was touched.
        if (ChangeDisplaySettingsEx(device, ref target, IntPtr.Zero, CdsTest, IntPtr.Zero) != 0)
        {
            return ControlResult.Fail("This display doesn't support that setting. Nothing was changed.");
        }

        var previous = current.Mode;
        previous.dmFields = DmWidth | DmHeight | DmFrequency | DmOrientation | DmPosition;
        if (ChangeDisplaySettingsEx(device, ref target, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero) != 0)
        {
            return ControlResult.Fail("Windows could not apply that setting. Nothing was changed.");
        }

        var now = Displays().FirstOrDefault(d => d.Device == device);
        var held = now is not null && Matches(now.Mode, target, action.Operation);
        if (held)
        {
            return ControlResult.Ok($"The display is now {now!.Mode.dmPelsWidth}x{now.Mode.dmPelsHeight} at {now.Mode.dmDisplayFrequency} Hz, {OrientationName(now.Mode.dmDisplayOrientation)}.");
        }

        // Rollback: put the previous mode back, and say so.
        var restored = ChangeDisplaySettingsEx(device, ref previous, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero) == 0;
        return restored
            ? ControlResult.Fail("The new setting did not hold, so the previous one was restored.")
            : ControlResult.Maybe("The new setting did not hold and the previous one could not be confirmed.");
    }

    private static bool Matches(DevMode now, DevMode wanted, string operation) => operation switch
    {
        "set_resolution" => now.dmPelsWidth == wanted.dmPelsWidth && now.dmPelsHeight == wanted.dmPelsHeight,
        "set_refresh" => now.dmDisplayFrequency == wanted.dmDisplayFrequency,
        _ => now.dmDisplayOrientation == wanted.dmDisplayOrientation,
    };

    private static ControlResult SetPrimary(DisplayInfo target)
    {
        if (target.Primary)
        {
            return ControlResult.Ok("That display is already the primary one.");
        }

        var all = Displays();
        var shiftX = target.Mode.dmPositionX;
        var shiftY = target.Mode.dmPositionY;
        foreach (var display in all)
        {
            var mode = display.Mode;
            mode.dmPositionX -= shiftX;
            mode.dmPositionY -= shiftY;
            mode.dmFields = DmPosition;
            var flags = CdsUpdateRegistry | CdsNoReset | (display.Device == target.Device ? CdsSetPrimary : 0);
            if (ChangeDisplaySettingsEx(display.Device, ref mode, IntPtr.Zero, flags, IntPtr.Zero) != 0)
            {
                // Nothing was committed yet (no reset): ask Windows to drop the pending change by re-applying the stored settings.
                ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
                return ControlResult.Fail("Windows refused to change the primary display. Nothing was changed.");
            }
        }

        var committed = ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero) == 0;
        var primary = Displays().FirstOrDefault(d => d.Primary);
        return committed && primary?.Device == target.Device
            ? ControlResult.Ok("That display is now the primary one.")
            : ControlResult.Maybe("The primary display change could not be confirmed.");
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref Rect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort Size;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice displayDevice, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string device, int mode, ref DevMode devMode, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? device, ref DevMode devMode, IntPtr window, uint flags, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
    private static extern int ChangeDisplaySettingsEx(string? device, IntPtr devMode, IntPtr window, uint flags, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint pathCount, IntPtr paths, uint modeCount, IntPtr modes, uint flags);
}
