namespace Jarvis.Infrastructure.Capabilities;

/// <summary>One fixed local drive. The percentage is derived, never stored, so it cannot disagree with the sizes.</summary>
public sealed record DriveStatus
{
    private DriveStatus(string name, long totalBytes, long freeBytes)
    {
        Name = name;
        TotalBytes = totalBytes;
        FreeBytes = freeBytes;
    }

    public string Name { get; }

    public long TotalBytes { get; }

    public long FreeBytes { get; }

    public long UsedBytes => TotalBytes - FreeBytes;

    public double UsedPercent => TotalBytes == 0 ? 0 : UsedBytes * 100.0 / TotalBytes;

    public static DriveStatus Create(string name, long totalBytes, long freeBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegative(totalBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(freeBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(freeBytes, totalBytes);
        return new DriveStatus(name, totalBytes, freeBytes);
    }
}

/// <summary>
/// The result of the read-only GetSystemStatus capability: what the machine reports about itself, as of one reading. Used memory
/// and the usage percentages are derived from the measured values, so the numbers always agree. CPU utilization is deliberately not
/// included: it needs two samples over time and is not a point-in-time reading.
/// </summary>
public sealed record SystemStatus
{
    private SystemStatus(
        string machineName,
        string operatingSystem,
        int logicalProcessors,
        long totalMemoryBytes,
        long availableMemoryBytes,
        TimeSpan uptime,
        IReadOnlyList<DriveStatus> drives)
    {
        MachineName = machineName;
        OperatingSystem = operatingSystem;
        LogicalProcessors = logicalProcessors;
        TotalMemoryBytes = totalMemoryBytes;
        AvailableMemoryBytes = availableMemoryBytes;
        Uptime = uptime;
        Drives = drives;
    }

    public string MachineName { get; }

    public string OperatingSystem { get; }

    public int LogicalProcessors { get; }

    public long TotalMemoryBytes { get; }

    public long AvailableMemoryBytes { get; }

    public long UsedMemoryBytes => TotalMemoryBytes - AvailableMemoryBytes;

    public double MemoryUsedPercent => TotalMemoryBytes == 0 ? 0 : UsedMemoryBytes * 100.0 / TotalMemoryBytes;

    public TimeSpan Uptime { get; }

    public IReadOnlyList<DriveStatus> Drives { get; }

    public static SystemStatus Create(
        string machineName,
        string operatingSystem,
        int logicalProcessors,
        long totalMemoryBytes,
        long availableMemoryBytes,
        TimeSpan uptime,
        IEnumerable<DriveStatus> drives)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineName);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatingSystem);
        ArgumentOutOfRangeException.ThrowIfLessThan(logicalProcessors, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(totalMemoryBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(availableMemoryBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(availableMemoryBytes, totalMemoryBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(uptime, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(drives);
        return new SystemStatus(machineName, operatingSystem, logicalProcessors, totalMemoryBytes, availableMemoryBytes, uptime, [.. drives]);
    }
}
