using System.Diagnostics;
using Jarvis.Brain;
using Jarvis.Infrastructure.Capabilities;

namespace Jarvis.Infrastructure.Windows;

/// <summary>
/// The explicit Windows tool set. Read-only tools run automatically; the two reversible tools always need the owner's approval
/// (enforced by the Brain from the classification declared here, not by the model). There is no shell, PowerShell, command prompt,
/// arbitrary path, arbitrary PID, file write, shutdown or other destructive tool. Process command lines are never read.
/// </summary>
public static class WindowsTools
{
    public const string GetSystemStatus = "get_system_status";
    public const string ListProcesses = "list_processes";
    public const string IsProcessRunning = "is_process_running";
    public const string ListFixedDrives = "list_fixed_drives";
    public const string OpenApplication = "open_application";
    public const string TerminateProcess = "terminate_process";

    public const int DefaultProcessLimit = 15;
    public const int MaxProcessLimit = 30;
    public const int MaxPidsReported = 10;

    public static ToolRegistry CreateRegistry(ISystemStatusProvider systemStatus, IProcessOperations? processes = null, int? ownProcessId = null)
    {
        ArgumentNullException.ThrowIfNull(systemStatus);
        var ops = processes ?? new SystemProcessOperations();
        var ownPid = ownProcessId ?? Environment.ProcessId;
        var nameParameter = new ToolParameter("name", "Process name such as notepad or discord (no path, no extension needed).", ToolParameterKind.String, true, 64);

        return new ToolRegistry(
        [
            new ToolDefinition(
                GetSystemStatus,
                "Get the real status of this computer: machine name, OS, CPU logical processors, memory (total, used, available), uptime and fixed drives.",
                [],
                ToolSafety.ReadOnlySafe,
                (_, _) => Task.FromResult(ToolResult.Ok(StatusToJson(systemStatus.Read()))),
                _ => "Read the system status"),

            new ToolDefinition(
                ListProcesses,
                "List the running processes that use the most memory (name, PID, memory in MB). Bounded; no command lines.",
                [new ToolParameter("limit", $"How many processes to list (1-{MaxProcessLimit}, default {DefaultProcessLimit}).", ToolParameterKind.Integer, false, Min: 1, Max: MaxProcessLimit)],
                ToolSafety.ReadOnlySafe,
                (args, _) =>
                {
                    var limit = args.GetInt("limit") ?? DefaultProcessLimit;
                    var top = ops.Snapshot()
                        .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(g => new { name = g.Key, instances = g.Count(), memoryMb = g.Sum(p => p.WorkingSetBytes) / (1024 * 1024), pid = g.OrderByDescending(p => p.WorkingSetBytes).First().Pid })
                        .OrderByDescending(p => p.memoryMb)
                        .Take(limit)
                        .ToList();
                    return Task.FromResult(ToolResult.Ok(new { count = top.Count, note = "Grouped by process name, largest memory first.", processes = top }));
                },
                _ => "List running processes"),

            new ToolDefinition(
                IsProcessRunning,
                "Check whether a process with the given name is running, and return its PID(s).",
                [nameParameter],
                ToolSafety.ReadOnlySafe,
                (args, _) =>
                {
                    var name = ProcessNames.Normalize(args.GetString("name"));
                    if (name is null)
                    {
                        return Task.FromResult(ToolResult.Error("That is not a valid process name."));
                    }

                    var matches = ops.Snapshot().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
                    return Task.FromResult(ToolResult.Ok(new
                    {
                        name,
                        running = matches.Count > 0,
                        count = matches.Count,
                        pids = matches.Select(p => p.Pid).Take(MaxPidsReported).ToArray(),
                    }));
                },
                args => $"Check whether '{args.GetString("name")}' is running"),

            new ToolDefinition(
                ListFixedDrives,
                "List the fixed local drives with total size, free space and used percentage.",
                [],
                ToolSafety.ReadOnlySafe,
                (_, _) => Task.FromResult(ToolResult.Ok(new { drives = StatusToJson(systemStatus.Read()).Drives })),
                _ => "List fixed drives"),

            new ToolDefinition(
                OpenApplication,
                $"Open an application. Only these are supported: {string.Join(", ", ApplicationAllowlist.DisplayNames)}. Requires the owner's approval.",
                [new ToolParameter("name", "Application name, for example Notepad, Calculator or File Explorer.", ToolParameterKind.String, true, 64)],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    var app = ApplicationAllowlist.Resolve(args.GetString("name"));
                    if (app is null)
                    {
                        return Task.FromResult(ToolResult.Error("Unsupported application."));
                    }

                    ops.Start(app.ExecutablePath);
                    return Task.FromResult(ToolResult.Ok(new { opened = app.DisplayName }));
                },
                args => $"Open the application '{ApplicationAllowlist.Resolve(args.GetString("name"))?.DisplayName ?? args.GetString("name")}'",
                (args, _) => Task.FromResult<ToolResult?>(ApplicationAllowlist.Resolve(args.GetString("name")) is null
                    ? ToolResult.Error($"Unsupported application. Supported: {string.Join(", ", ApplicationAllowlist.DisplayNames)}.")
                    : null)),

            new ToolDefinition(
                TerminateProcess,
                "Close (terminate) a running process by name. Requires the owner's approval. Refuses system, critical or ambiguous targets; never takes a PID.",
                [nameParameter],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    var check = TerminationGuard.Check(args.GetString("name"), ops.Snapshot(), ownPid);
                    if (check.Refusal is not null)
                    {
                        return Task.FromResult(check.Refusal);
                    }

                    var killed = ops.Terminate(check.Target!.Pid);
                    return Task.FromResult(killed
                        ? ToolResult.Ok(new { terminated = check.Target.Name, pid = check.Target.Pid })
                        : ToolResult.Error("The process could not be terminated."));
                },
                args => $"Terminate the process '{args.GetString("name")}'",
                (args, _) => Task.FromResult(TerminationGuard.Check(args.GetString("name"), ops.Snapshot(), ownPid).Refusal)),
        ]);
    }

    private static StatusJson StatusToJson(SystemStatus s) => new(
        s.MachineName,
        s.OperatingSystem,
        s.LogicalProcessors,
        Math.Round(s.Uptime.TotalHours, 1),
        new MemoryJson(
            Math.Round(s.TotalMemoryBytes / 1073741824.0, 1),
            Math.Round(s.UsedMemoryBytes / 1073741824.0, 1),
            Math.Round(s.AvailableMemoryBytes / 1073741824.0, 1),
            Math.Round(s.MemoryUsedPercent, 1)),
        [.. s.Drives.Select(d => new DriveJson(
            d.Name,
            Math.Round(d.TotalBytes / 1073741824.0, 1),
            Math.Round(d.FreeBytes / 1073741824.0, 1),
            Math.Round(d.UsedPercent, 1)))]);

    private sealed record MemoryJson(double TotalGb, double UsedGb, double AvailableGb, double UsedPercent);

    private sealed record DriveJson(string Drive, double TotalGb, double FreeGb, double UsedPercent);

    private sealed record StatusJson(string Machine, string Os, int LogicalProcessors, double UptimeHours, MemoryJson Memory, DriveJson[] Drives);
}

/// <summary>A running process as the tools see it. No command line, ever.</summary>
public sealed record ProcessInfo(string Name, int Pid, long WorkingSetBytes, int SessionId);

/// <summary>The only way tools touch processes; tests replace it.</summary>
public interface IProcessOperations
{
    IReadOnlyList<ProcessInfo> Snapshot();

    void Start(string executablePath);

    bool Terminate(int pid);
}

public sealed class SystemProcessOperations : IProcessOperations
{
    public IReadOnlyList<ProcessInfo> Snapshot()
    {
        var result = new List<ProcessInfo>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    result.Add(new ProcessInfo(process.ProcessName, process.Id, process.WorkingSet64, process.SessionId));
                }
                catch (Exception failure) when (failure is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // The process ended or is not readable; it is simply not listed.
                }
            }
        }

        return result;
    }

    public void Start(string executablePath)
    {
        using var started = Process.Start(new ProcessStartInfo(executablePath) { UseShellExecute = false });
    }

    public bool Terminate(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: false);
            return process.WaitForExit(5000);
        }
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

public static class ProcessNames
{
    /// <summary>A plain process name: letters, digits, dot, dash, underscore or space; ".exe" stripped; never all digits (no PIDs).</summary>
    public static string? Normalize(string? raw)
    {
        var name = raw?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name.Length is 0 or > 64 || name.All(char.IsDigit) || !name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or ' ')
            ? null
            : name;
    }
}

public sealed record AllowedApplication(string DisplayName, string ExecutablePath);

/// <summary>
/// The only applications JARVIS can open: a fixed allowlist mapped to fixed Windows paths. Arbitrary paths, switches and command
/// strings never resolve.
/// </summary>
public static class ApplicationAllowlist
{
    private static readonly string System32 = Environment.SystemDirectory;
    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    private static readonly AllowedApplication Notepad = new("Notepad", Path.Combine(System32, "notepad.exe"));
    private static readonly AllowedApplication Calculator = new("Calculator", Path.Combine(System32, "calc.exe"));
    private static readonly AllowedApplication Explorer = new("File Explorer", Path.Combine(Windows, "explorer.exe"));

    private static readonly Dictionary<string, AllowedApplication> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notepad"] = Notepad,
        ["notepad.exe"] = Notepad,
        ["المفكرة"] = Notepad,
        ["calculator"] = Calculator,
        ["calc"] = Calculator,
        ["calc.exe"] = Calculator,
        ["الحاسبة"] = Calculator,
        ["file explorer"] = Explorer,
        ["explorer"] = Explorer,
        ["explorer.exe"] = Explorer,
        ["windows explorer"] = Explorer,
        ["مستكشف الملفات"] = Explorer,
    };

    public static IReadOnlyList<string> DisplayNames => ["Notepad", "Calculator", "File Explorer"];

    public static AllowedApplication? Resolve(string? name) =>
        name is not null && Aliases.TryGetValue(name.Trim(), out var app) ? app : null;
}

public sealed record TerminationCheck(ToolResult? Refusal, ProcessInfo? Target);

/// <summary>
/// Decides, from a process snapshot, whether a termination request may proceed: valid plain name, not JARVIS itself or the process
/// that hosts it, not a protected or session-0 system process, and exactly one matching instance. Several matches are never
/// terminated together; the result tells the model how many there are so it can ask the owner.
/// </summary>
public static class TerminationGuard
{
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "memcompression", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsm",
        "svchost", "dwm", "explorer", "sihost", "taskhostw", "fontdrvhost", "spoolsv", "searchindexer", "msmpeng", "nissrv",
        "securityhealthservice", "securityhealthsystray", "conhost", "ctfmon", "runtimebroker", "audiodg", "wudfhost",
        "dotnet", "jarvis", "jarvis.host", "testhost", "vsdbg", "devenv", "windowsterminal", "powershell", "pwsh", "cmd",
    };

    public static TerminationCheck Check(string? rawName, IReadOnlyList<ProcessInfo> processes, int ownProcessId)
    {
        var name = ProcessNames.Normalize(rawName);
        if (name is null)
        {
            return Refuse("That is not a valid process name. Provide a plain process name, not a PID or path.");
        }

        if (Protected.Contains(name))
        {
            return Refuse($"'{name}' is a protected system, development or JARVIS process and will not be terminated.");
        }

        var matches = processes.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Any(p => p.Pid == ownProcessId))
        {
            return Refuse("JARVIS will not terminate itself.");
        }

        if (matches.Count == 0)
        {
            return Refuse($"No running process named '{name}' was found.");
        }

        if (matches.Any(p => p.SessionId == 0))
        {
            return Refuse($"'{name}' is a system service process and will not be terminated.");
        }

        return matches.Count > 1
            ? Refuse($"There are {matches.Count} running processes named '{name}' (PIDs: {string.Join(", ", matches.Select(p => p.Pid).Take(WindowsTools.MaxPidsReported))}). Nothing was terminated; ask the owner what to do.")
            : new TerminationCheck(null, matches[0]);
    }

    private static TerminationCheck Refuse(string message) => new(ToolResult.Error(message), null);
}
