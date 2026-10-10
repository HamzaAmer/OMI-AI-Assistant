using System.Runtime.InteropServices;

namespace Jarvis.Infrastructure.Capabilities;

/// <summary>The read-only GetSystemStatus capability. It reads machine state and changes nothing.</summary>
public interface ISystemStatusProvider
{
    SystemStatus Read();
}

/// <summary>
/// Reads the real state of the local Windows machine with standard .NET APIs: machine name, OS description, logical processor count,
/// uptime (the system tick count), fixed drives (<see cref="DriveInfo"/>) and physical memory. Physical memory comes from the
/// Win32 GlobalMemoryStatusEx call, which is the exact source Windows itself uses; .NET has no public API for the figure that is
/// not limited by the process. No shell, PowerShell, WMI, elevated rights or writes are involved.
/// </summary>
public sealed class WindowsSystemStatusProvider : ISystemStatusProvider
{
    public SystemStatus Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("GetSystemStatus is implemented for Windows only.");
        }

        var (total, available) = ReadPhysicalMemory();
        var drives = DriveInfo.GetDrives()
            .Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady)
            .Select(drive => DriveStatus.Create(drive.Name, drive.TotalSize, Math.Min(drive.AvailableFreeSpace, drive.TotalSize)));

        return SystemStatus.Create(
            Environment.MachineName,
            RuntimeInformation.OSDescription,
            Environment.ProcessorCount,
            total,
            available,
            TimeSpan.FromMilliseconds(Environment.TickCount64),
            drives);
    }

    private static (long Total, long Available) ReadPhysicalMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            throw new InvalidOperationException("Windows did not report physical memory.", new System.ComponentModel.Win32Exception());
        }

        var total = checked((long)status.TotalPhysical);
        return (total, Math.Min(checked((long)status.AvailablePhysical), total));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}
