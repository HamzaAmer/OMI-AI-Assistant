using System.Globalization;
using System.Text;

namespace Jarvis.Infrastructure.Capabilities;

/// <summary>Turns a system status reading into readable text. Pure; reused by any channel that shows it.</summary>
public static class SystemStatusFormatter
{
    public static string Format(SystemStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var text = new StringBuilder();
        text.AppendLine($"Machine: {status.MachineName}");
        text.AppendLine($"OS: {status.OperatingSystem}");
        text.AppendLine($"CPU: {status.LogicalProcessors} logical processors");
        text.AppendLine($"Uptime: {FormatUptime(status.Uptime)}");
        text.AppendLine();
        text.AppendLine("Memory:");
        text.AppendLine($"  Used: {FormatBytes(status.UsedMemoryBytes)} ({Percent(status.MemoryUsedPercent)})");
        text.AppendLine($"  Available: {FormatBytes(status.AvailableMemoryBytes)}");
        text.AppendLine($"  Total: {FormatBytes(status.TotalMemoryBytes)}");
        text.AppendLine();
        text.AppendLine("Drives:");
        if (status.Drives.Count == 0)
        {
            text.AppendLine("  (no fixed drives reported)");
        }

        foreach (var drive in status.Drives)
        {
            text.AppendLine($"  {drive.Name}  {FormatBytes(drive.UsedBytes)} used of {FormatBytes(drive.TotalBytes)} ({Percent(drive.UsedPercent)}), {FormatBytes(drive.FreeBytes)} free");
        }

        return text.ToString().TrimEnd();
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes} B")
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.0} {units[unit]}");
    }

    public static string FormatUptime(TimeSpan uptime) =>
        uptime.TotalDays >= 1
            ? $"{(int)uptime.TotalDays}d {uptime.Hours}h {uptime.Minutes}m"
            : $"{uptime.Hours}h {uptime.Minutes}m";

    private static string Percent(double value) => string.Create(CultureInfo.InvariantCulture, $"{value:0.0}%");
}
