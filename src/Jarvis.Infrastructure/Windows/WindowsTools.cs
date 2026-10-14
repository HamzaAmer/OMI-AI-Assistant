using System.Diagnostics;
using Jarvis.Brain;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Control;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.SystemControl;
using Jarvis.Infrastructure.Runtime;

namespace Jarvis.Infrastructure.Windows;

/// <summary>
/// The explicit Windows tool set. Read-only tools run automatically. Opening an installed application is a low-risk device action: it
/// needs no tap, but it is resolved through the trusted application catalog and still goes through the protected Application path
/// (policy, audit, capability runtime). Closing an application always needs the owner's approval. Both classifications are declared
/// here and enforced by the Brain, not by the model. There is no shell, PowerShell, command prompt, arbitrary path or command line,
/// arbitrary PID, file write, shutdown or other destructive tool. Process command lines are never read. The action tools never touch
/// Windows here: their executor hands the call to the protected path. Only registry-side checks, which change nothing, run first.
/// </summary>
public static class WindowsTools
{
    public const string GetSystemStatus = "get_system_status";
    public const string ListProcesses = "list_processes";
    public const string IsProcessRunning = "is_process_running";
    public const string ListFixedDrives = "list_fixed_drives";
    public const string OpenApplication = "open_application";
    public const string TerminateProcess = "terminate_process";
    public const string FindApplications = "find_applications";
    public const string ListInstalledApplications = "list_installed_applications";
    public const string IsApplicationRunning = "is_application_running";
    public const string ListOpenApplications = "list_open_applications";
    public const string ListApplicationWindows = "list_application_windows";
    public const string GetActiveWindow = "get_active_window";
    public const string GetWindowInfo = "get_window_info";
    public const string InspectWindowUi = "inspect_window_ui";
    public const string FindUiElement = "find_ui_element";
    public const string FocusWindow = "focus_window";
    public const string MinimizeWindow = "minimize_window";
    public const string MaximizeWindow = "maximize_window";
    public const string RestoreWindow = "restore_window";
    public const string CloseApplication = "close_application";
    public const string InvokeUiElement = "invoke_ui_element";
    public const string SetUiText = "set_ui_text";
    public const string ScrollUi = "scroll_ui";
    public const string SetUiRange = "set_ui_range";

    public const int MaxApplicationResults = 10;
    public const int MaxListedApplications = 25;

    public const int DefaultProcessLimit = 15;
    public const int MaxProcessLimit = 30;
    public const int MaxPidsReported = 10;

    public static ToolRegistry CreateRegistry(
        ISystemStatusProvider systemStatus,
        IReversibleActionExecutor reversibleActions,
        IProcessOperations? processes = null,
        int? ownProcessId = null,
        IApplicationCatalog? applications = null,
        DesktopControl? desktop = null,
        ISystemBackend? system = null,
        ComputerControl? computer = null,
        ControlSuite? control = null)
    {
        ArgumentNullException.ThrowIfNull(systemStatus);
        ArgumentNullException.ThrowIfNull(reversibleActions);
        var ops = processes ?? new SystemProcessOperations();
        var ownPid = ownProcessId ?? Environment.ProcessId;
        var catalog = applications ?? ApplicationCatalog.Default;
        var desk = desktop ?? DesktopControl.Default;
        var classifier = new ActionClassifier(catalog, desk, computer);
        var nameParameter = new ToolParameter("name", "Process name such as notepad or discord (no path, no extension needed).", ToolParameterKind.String, true, 64);

        var registry = new ToolRegistry(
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
                FindApplications,
                "Search the installed desktop applications by name. Returns up to 10 matches with their name, an opaque id and whether each is running. Use it when the owner asks what is installed or the name is unclear.",
                [new ToolParameter("query", "Part of the application name, for example spotify or code.", ToolParameterKind.String, true, 64)],
                ToolSafety.ReadOnlySafe,
                (args, _) =>
                {
                    var running = ops.Snapshot();
                    var found = catalog.Search(args.GetString("query"), MaxApplicationResults);
                    return Task.FromResult(ToolResult.Ok(new
                    {
                        count = found.Count,
                        applications = found.Select(a => new { name = a.DisplayName, id = a.Id, running = IsRunning(a, running) }).ToArray(),
                    }));
                },
                args => $"Search installed applications for '{args.GetString("query")}'"),

            new ToolDefinition(
                ListInstalledApplications,
                $"List installed desktop applications (names only, at most {MaxListedApplications}). With an optional filter it lists only matching ones. With many applications it returns a count and a sample: then use find_applications.",
                [new ToolParameter("filter", "Optional text the application name must match.", ToolParameterKind.String, false, 64)],
                ToolSafety.ReadOnlySafe,
                (args, _) =>
                {
                    var filter = args.GetString("filter");
                    var all = catalog.Search(filter, int.MaxValue);
                    var shown = all.Take(MaxListedApplications).Select(a => a.DisplayName).ToArray();
                    return Task.FromResult(ToolResult.Ok(new
                    {
                        total = all.Count,
                        shown = shown.Length,
                        applications = shown,
                        note = all.Count > shown.Length ? "More applications exist. Use find_applications with a name to look for a specific one." : null,
                    }));
                },
                _ => "List installed applications"),

            new ToolDefinition(
                IsApplicationRunning,
                "Check whether an installed application (by its name, for example Spotify or Visual Studio Code) is running. Use this instead of is_process_running when the owner names an application.",
                [new ToolParameter("name", "Application name as the owner said it.", ToolParameterKind.String, true, 64)],
                ToolSafety.ReadOnlySafe,
                (args, _) =>
                {
                    switch (catalog.Resolve(args.GetString("name")))
                    {
                        case AppResolution.Unique unique:
                            var instances = ops.Snapshot().Count(p => MatchesHint(unique.App, p));
                            return Task.FromResult(ToolResult.Ok(new { application = unique.App.DisplayName, running = instances > 0, processes = instances }));
                        case AppResolution.Ambiguous ambiguous:
                            return Task.FromResult(ToolResult.Error(AmbiguityMessage(args.GetString("name"), ambiguous.Candidates, "Nothing was checked")));
                        case AppResolution.Restricted:
                            return Task.FromResult(ToolResult.Error("That is a system-management or shell tool; JARVIS does not manage it."));
                        default:
                            return Task.FromResult(ToolResult.Error($"No installed application matches '{args.GetString("name")}'. Try find_applications."));
                    }
                },
                args => $"Check whether the application '{args.GetString("name")}' is running"),

            new ToolDefinition(
                OpenApplication,
                "Open an installed desktop application by its name, for example Spotify, Discord, Chrome or Visual Studio Code. It is looked up in the installed-application catalog: never pass a path, a command or arguments. Opening an ordinary application needs no approval. If several applications match, nothing is opened and the matches are returned: ask the owner which one. Shells, terminals and system-management tools are refused.",
                [new ToolParameter("name", "Application name as the owner said it.", ToolParameterKind.String, true, 64)],
                ToolSafety.LowRiskAction,
                (args, ct) => reversibleActions.ExecuteAsync(OpenApplication, args, ct),
                args => $"Open the application '{(catalog.Resolve(args.GetString("name")) is AppResolution.Unique u ? u.App.DisplayName : args.GetString("name"))}'",
                (args, _) =>
                {
                    var resolved = catalog.Resolve(args.GetString("name"));
                    var refusal = OpenRefusal(resolved, args.GetString("name"));
                    if (refusal is null && resolved is AppResolution.Unique unique)
                    {
                        desk.DeclareApplication(unique.App.DisplayName);
                    }

                    return Task.FromResult(refusal);
                }),

            new ToolDefinition(
                TerminateProcess,
                "FORCE-terminate a running application (or process) by name, for example Spotify. Requires the owner's approval. This is stronger than close_application: use it only when the owner explicitly asks to force close or kill, or after a normal close failed and the owner explicitly agreed to force it. It refuses system, critical, shell or ambiguous targets and never takes a PID or a path.",
                [nameParameter],
                ToolSafety.ReversibleAction,
                (args, ct) => reversibleActions.ExecuteAsync(TerminateProcess, args, ct),
                args => catalog.Resolve(args.GetString("name")) is AppResolution.Unique u
                    ? $"Close the application '{u.App.DisplayName}'"
                    : $"Terminate the process '{args.GetString("name")}'",
                (args, _) => Task.FromResult(TerminationGuard.Check(args.GetString("name"), ops.Snapshot(), ownPid, catalog).Refusal)),

            .. DesktopTools.Create(desk, classifier, catalog, reversibleActions),
            .. SystemTools.Create(system ?? WindowsSystemBackend.Default, reversibleActions),
            .. ComputerTools.Create(computer ?? ComputerControl.Default, reversibleActions, catalog, desk),
            .. (control is null ? [] : ControlTools.Create(control, reversibleActions)),
        ]);

        // Per-command targets: the desktop keeps each command's current application and window separately.
        registry.CommandStarted += desk.BeginCommand;
        registry.CommandEnded += desk.EndCommand;
        return registry;
    }

    public static bool MatchesHint(AppEntry app, ProcessInfo process) =>
        app.ProcessHints.Any(h => string.Equals(h, process.Name, StringComparison.OrdinalIgnoreCase));

    private static bool IsRunning(AppEntry app, IReadOnlyList<ProcessInfo> processes) => processes.Any(p => MatchesHint(app, p));

    public static string AmbiguityMessage(string? query, IReadOnlyList<AppEntry> candidates, string consequence) =>
        $"Several applications match '{query}': {string.Join(", ", candidates.Select(c => c.DisplayName))}. {consequence}. Ask the owner which one they mean.";

    /// <summary>Why an open request cannot go ahead before anything is executed, or null if it can.</summary>
    public static ToolResult? OpenRefusal(AppResolution resolution, string? query) => resolution switch
    {
        AppResolution.Unique => null,
        AppResolution.Ambiguous ambiguous => ToolResult.Error(AmbiguityMessage(query, ambiguous.Candidates, "Nothing was opened")),
        AppResolution.Restricted => ToolResult.Error("That is a shell, terminal or system-management tool. JARVIS does not launch those, so nothing was opened."),
        _ => ToolResult.Error($"No installed application matches '{query}'. Nothing was opened. Try find_applications to see what is installed."),
    };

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

/// <summary>
/// Carries out an owner-approved reversible action. The implementation must send it through the protected execution path; the Brain
/// calls it only after the owner approved exactly this call, and stamps that approval on the arguments.
/// </summary>
public interface IReversibleActionExecutor
{
    Task<ToolResult> ExecuteAsync(string toolName, ToolArguments approvedArguments, CancellationToken cancellationToken = default);
}

/// <summary>A running process as the tools see it. No command line, ever.</summary>
public sealed record ProcessInfo(string Name, int Pid, long WorkingSetBytes, int SessionId, int ParentPid = 0);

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
                    result.Add(new ProcessInfo(process.ProcessName, process.Id, process.WorkingSet64, process.SessionId, ProcessParents.Of(process.Id)));
                }
                catch (Exception failure) when (failure is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // The process ended or is not readable; it is simply not listed.
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Starts a trusted catalog launch target: a <c>shell:AppsFolder\...</c> reference or a Start Menu shortcut, which the shell opens
    /// exactly as the Start menu would. Targets only ever come from the application catalog, never from the model; no arguments are added.
    /// </summary>
    public void Start(string launchTarget)
    {
        var viaShell = launchTarget.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || launchTarget.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
        using var started = Process.Start(new ProcessStartInfo(launchTarget) { UseShellExecute = viaShell });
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

        return name.Length is 0 or > 64 || name.All(char.IsDigit) || !name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or ' ' or '+')
            ? null
            : name;
    }
}

/// <summary>The parent process id of a process, read with the least access Windows allows. 0 when it cannot be read.</summary>
internal static class ProcessParents
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct BasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr handle, int informationClass, ref BasicInformation information, int length, out int returned);

    public static int Of(int pid)
    {
        try
        {
            var handle = OpenProcess(0x1000, false, pid);
            if (handle == IntPtr.Zero)
            {
                return 0;
            }

            try
            {
                var information = new BasicInformation();
                return NtQueryInformationProcess(handle, 0, ref information, System.Runtime.InteropServices.Marshal.SizeOf<BasicInformation>(), out _) == 0
                    ? (int)information.InheritedFromUniqueProcessId
                    : 0;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
        catch (Exception failure) when (failure is DllNotFoundException or EntryPointNotFoundException or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }
}

/// <summary>The outcome of a termination check: a refusal, or the application's processes to close, main process first.</summary>
public sealed record TerminationCheck(ToolResult? Refusal, IReadOnlyList<ProcessInfo> Targets, bool NotRunning = false)
{
    public ProcessInfo? Target => Targets.Count > 0 ? Targets[0] : null;
}

/// <summary>
/// Decides, from a process snapshot, whether a termination request may proceed: a valid plain name, not JARVIS itself or the process
/// that hosts it, not a protected, shell or session-0 system process, and exactly one running instance of the application. An
/// application that runs as a tree of same-named processes (browsers, Electron apps) has one main process whose parent is not one
/// of them; that group is closed together. Several separate instances are never closed together: the result says how many there are
/// so the owner can decide. A name that matches several installed applications is refused with the candidates.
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

    public static TerminationCheck Check(string? rawName, IReadOnlyList<ProcessInfo> processes, int ownProcessId, IApplicationCatalog? catalog = null)
    {
        var name = ProcessNames.Normalize(rawName);
        if (name is null)
        {
            return Refuse("That is not a valid process name. Provide a plain application or process name, not a PID or path.");
        }

        if (Protected.Contains(name))
        {
            return Refuse($"'{name}' is a protected system, development or JARVIS process and will not be terminated.");
        }

        IReadOnlyList<string> names = [name];
        var label = name;
        switch (catalog?.Resolve(rawName))
        {
            case AppResolution.Unique unique:
                label = unique.App.DisplayName;
                names = unique.App.ProcessHints.Count > 0 ? unique.App.ProcessHints : [name];
                break;
            case AppResolution.Ambiguous ambiguous:
                return Refuse(WindowsTools.AmbiguityMessage(rawName, ambiguous.Candidates, "Nothing was terminated"));
            case AppResolution.Restricted:
                return Refuse($"'{name}' is a shell or system-management tool and will not be terminated.");
        }

        if (names.Any(n => Protected.Contains(n)))
        {
            names = [.. names.Where(n => !Protected.Contains(n))];
            if (names.Count == 0)
            {
                return Refuse($"'{label}' is a protected system, development or JARVIS process and will not be terminated.");
            }
        }

        var matches = processes.Where(p => names.Contains(p.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (matches.Any(p => p.Pid == ownProcessId))
        {
            return Refuse("JARVIS will not terminate itself.");
        }

        if (matches.Count == 0)
        {
            return new TerminationCheck(ToolResult.Error($"'{label}' is not running."), [], NotRunning: true);
        }

        if (matches.Any(p => p.SessionId == 0))
        {
            return Refuse($"'{label}' is a system service process and will not be terminated.");
        }

        var pids = matches.Select(p => p.Pid).ToHashSet();
        var roots = matches.Where(p => !pids.Contains(p.ParentPid)).ToList();
        if (roots.Count != 1)
        {
            return Refuse($"There are {roots.Count} separate running instances of '{label}' (PIDs: {string.Join(", ", roots.Select(p => p.Pid).Take(WindowsTools.MaxPidsReported))}). Nothing was terminated; ask the owner what to do.");
        }

        return new TerminationCheck(null, [roots[0], .. matches.Where(p => p.Pid != roots[0].Pid)]);
    }

    private static TerminationCheck Refuse(string message) => new(ToolResult.Error(message), []);
}
