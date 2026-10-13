using System.Runtime.InteropServices;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.SystemControl;

namespace Jarvis.Shell;

/// <summary>Reads a compact machine status. Read-only; never changes anything. Tests supply a fake.</summary>
public interface IStatusSource
{
    /// <summary>
    /// <paramref name="full"/> also reads the slower values (brightness, battery, connectivity); a light read reuses their last values,
    /// so the shell can refresh every few seconds without hammering the system.
    /// </summary>
    Task<StatusSnapshot> ReadAsync(bool full, CancellationToken cancellationToken);
}

/// <summary>The open application windows, from Application Control's read side.</summary>
public interface IAppSource
{
    IReadOnlyList<AppItem> Read();
}

/// <summary>
/// A light, bounded machine reading: CPU from the system's own counters, memory from one API call, storage from the system drive only
/// (cached), and the slower device values (battery, connectivity, brightness) only on a full read. Nothing here enumerates processes.
/// </summary>
public sealed class WindowsStatusSource(ISystemBackend system) : IStatusSource
{
    private static readonly TimeSpan StorageLifetime = TimeSpan.FromSeconds(30);

    private long _lastIdle;
    private long _lastTotal;
    private StatusSnapshot _slow = new();
    private (string Text, double Percent)? _storage;
    private DateTimeOffset _storageAt = DateTimeOffset.MinValue;

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    public async Task<StatusSnapshot> ReadAsync(bool full, CancellationToken cancellationToken)
    {
        double? cpu = null;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var total = kernel + user;
            if (_lastTotal > 0 && total > _lastTotal)
            {
                cpu = Math.Round(100.0 * ((total - _lastTotal) - (idle - _lastIdle)) / (total - _lastTotal), 0);
            }

            _lastIdle = idle;
            _lastTotal = total;
        }

        string? ramText = null;
        double? ram = null;
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref memory) && memory.TotalPhys > 0)
        {
            ram = memory.MemoryLoad;
            var used = memory.TotalPhys - memory.AvailPhys;
            ramText = $"{used / 1073741824.0:0.0} / {memory.TotalPhys / 1073741824.0:0.0} GB";
        }

        var now = DateTimeOffset.UtcNow;
        if (_storage is null || now - _storageAt > StorageLifetime)
        {
            try
            {
                var root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";
                var drive = new DriveInfo(root);
                _storage = (
                    $"{root.TrimEnd('\\')} {drive.AvailableFreeSpace / 1073741824.0:0} GB free of {drive.TotalSize / 1073741824.0:0} GB",
                    Math.Round(100.0 * (drive.TotalSize - drive.AvailableFreeSpace) / drive.TotalSize, 0));
                _storageAt = now;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The panel keeps its last storage line.
            }
        }

        var storage = _storage?.Text;
        double? storagePercent = _storage?.Percent;

        var audio = system.GetAudio();
        if (full)
        {
            var light = system.GetBrightness();
            var battery = system.GetBattery();
            string? wifi = null;
            bool? bluetooth = null;
            try
            {
                var network = await system.GetNetworkAsync().WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                wifi = network.Wifi.Supported ? (network.Wifi.On ? (network.WifiName ?? "On") : "Off") : null;
                bluetooth = network.Bluetooth.Supported ? network.Bluetooth.On : null;
            }
            catch (Exception failure) when (failure is TimeoutException or InvalidOperationException or COMException)
            {
                // Connectivity is simply not shown this round.
            }

            _slow = new StatusSnapshot
            {
                BrightnessPercent = light.Supported ? light.Percent : null,
                BatteryPercent = battery.Present ? battery.Percent : null,
                Charging = battery.Present ? battery.Charging || battery.OnAcPower : null,
                WifiText = wifi,
                BluetoothOn = bluetooth,
            };
        }

        return _slow with
        {
            CpuPercent = cpu,
            RamPercent = ram,
            RamText = ramText,
            StorageText = storage,
            StoragePercent = storagePercent,
            VolumePercent = audio?.Percent,
            Muted = audio?.Muted,
        };
    }
}

public sealed class DesktopAppSource(DesktopControl desktop) : IAppSource
{
    public const int MaxApps = 8;

    public IReadOnlyList<AppItem> Read() =>
        [.. desktop.Windows()
            .OrderByDescending(w => w.Active)
            .ThenBy(w => w.Application, StringComparer.OrdinalIgnoreCase)
            .Take(MaxApps)
            .Select(w => new AppItem(w.Application, w.Title, w.Id, w.Active, w.State.ToString()))];
}
