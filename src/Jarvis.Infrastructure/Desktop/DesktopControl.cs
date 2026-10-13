using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Jarvis.Brain;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Desktop;

/// <summary>
/// Windows and UI-element control for ordinary desktop applications. It discovers top-level windows, hides every restricted surface
/// (shells and terminals, system-management and security tools, credential and consent prompts, JARVIS itself), gives each window and
/// element an opaque id, and performs window and UI Automation operations. Ids are derived from live facts and are always
/// re-resolved against the current desktop before anything is done: a stale id resolves to nothing. The model never sees or supplies
/// a native handle, a process id or a coordinate. This class decides nothing about authority: policy and audit sit above it.
/// </summary>
public sealed partial class DesktopControl(
    IWindowSystem windows, IUiAutomation ui, IProcessOperations processes, IApplicationCatalog catalog, int ownProcessId, TimeProvider time,
    TimeSpan? accessibilityWarmUp = null,
    TimeSpan? elementCacheLifetime = null,
    TimeSpan? readLimit = null,
    TimeSpan? slowWindowCoolDown = null,
    int maxStuckReads = 3,
    TimeSpan? windowReadyWait = null)
{
    public const int MaxWindowsListed = 15;
    public const int MaxApplicationsListed = 20;
    public const int MaxElementsListed = 20;
    public const int MaxNodes = 500;
    public const int MaxTitleLength = 80;
    private const int SparseTreeThreshold = 6;
    private static readonly TimeSpan DefaultAccessibilityWarmUp = TimeSpan.FromMilliseconds(800);

    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(15);

    // Surfaces that are never automated: shells and terminals, script hosts, system management and security tools, consent and
    // credential prompts, remote sessions, the system settings app, shell internals.
    private static readonly HashSet<string> NeverAutomated = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "powershell_ise", "pwsh", "cmd", "wt", "windowsterminal", "openconsole", "conhost", "wsl", "wslhost", "bash", "sh",
        "python", "pythonw", "cscript", "wscript", "mshta", "regedit", "mmc", "taskmgr", "secpol", "gpedit", "compmgmt", "diskmgmt", "services",
        "eventvwr", "perfmon", "resmon", "msconfig", "mstsc", "consent", "credentialuibroker", "logonui", "lockapp", "winlogon", "userinit",
        "securityhealthsystray", "securityhealthui", "sechealthui", "systemsettings", "dwm", "csrss", "sihost", "startmenuexperiencehost",
        "shellexperiencehost", "textinputhost", "searchhost", "searchapp", "runtimebroker", "taskhostw", "fontdrvhost", "jarvis", "jarvis.host",
        "dotnet", "testhost", "vsdbg",
    };

    private static readonly string[] NeverAutomatedTitles =
    [
        "user account control", "windows security", "windows hello", "credential", "sign in to windows", "enter your password", "security alert",
    ];

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow",
        "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow", "Shell_InputSwitchTopLevelWindow", "ApplicationManager_DesktopShellWindow",
    };

    private static readonly TimeSpan DefaultElementCacheLifetime = TimeSpan.FromSeconds(3);

    private readonly object _cacheGate = new();
    private readonly Dictionary<string, (long At, IReadOnlyList<UiElementInfo> Elements)> _elementCache = [];
    private readonly object _gate = new();
    private string? _currentWindowId;
    private DateTimeOffset _currentAt;

    // Per-command targets. Each running command has its own current application and window, so concurrent commands can never overwrite
    // one another. A command that completed with a confirmed target publishes it; a failed or unconfirmed one publishes nothing.
    private readonly Dictionary<string, CommandTarget> _commands = [];
    private readonly List<PublishedTarget> _published = [];
    private long _sequence;

    private sealed class CommandTarget(long startedAt, DateTimeOffset at)
    {
        public long StartedAt { get; } = startedAt;

        public string? Application { get; set; }

        public string? WindowId { get; set; }

        public bool Confirmed { get; set; }

        public DateTimeOffset At { get; set; } = at;
    }

    private sealed record PublishedTarget(string Application, string? WindowId, long StartedAt, long CompletedAt, DateTimeOffset At);

    private readonly record struct Candidate(string Application, string? WindowId, long StartedAt, long CompletedAt);

    /// <summary>A command starts. Called by the Brain through the registry.</summary>
    public void BeginCommand(string commandId)
    {
        lock (_gate)
        {
            _commands[commandId] = new CommandTarget(++_sequence, time.GetUtcNow());
        }
    }

    /// <summary>A command ended. Only a target it actually confirmed (an existing window it resolved or acted on, or an application it opened) is kept.</summary>
    public void EndCommand(string commandId)
    {
        lock (_gate)
        {
            if (!_commands.Remove(commandId, out var target))
            {
                return;
            }

            if (target.Confirmed && target.Application is not null)
            {
                _published.Add(new PublishedTarget(target.Application, target.WindowId, target.StartedAt, ++_sequence, time.GetUtcNow()));
                var cutoff = time.GetUtcNow() - SessionLifetime;
                _published.RemoveAll(p => p.At < cutoff);
                while (_published.Count > 8)
                {
                    _published.RemoveAt(0);
                }
            }
        }
    }

    /// <summary>The command declares the application it is starting, so a follow-up can refer to it before its window exists.</summary>
    public void DeclareApplication(string application)
    {
        lock (_gate)
        {
            if (CurrentCommand() is { } mine)
            {
                mine.Application = application;
                mine.WindowId = null;
                mine.Confirmed = false;
                mine.At = time.GetUtcNow();
            }
        }
    }

    /// <summary>The declared application really was started.</summary>
    public void ConfirmApplication(string application)
    {
        lock (_gate)
        {
            if (CurrentCommand() is { } mine)
            {
                mine.Application = application;
                mine.Confirmed = true;
                mine.At = time.GetUtcNow();
            }
        }
    }

    // Caller holds _gate. The running command this code works for, or null (outside any command, or for an unknown id).
    private CommandTarget? CurrentCommand() =>
        CommandScope.Current is { } id && _commands.TryGetValue(id, out var target) ? target : null;

    // Caller holds _gate. What a missing target could mean for the current command: its own target if it has one, otherwise the targets of
    // other running commands and of recently completed ones. A completed target is superseded by a command that started after it completed
    // (that is, one that ran after it, not beside it).
    private List<Candidate> ImpliedCandidates(CommandTarget mine)
    {
        var now = time.GetUtcNow();
        if (mine.Application is not null && now - mine.At <= SessionLifetime)
        {
            return [new Candidate(mine.Application, mine.WindowId, mine.StartedAt, long.MaxValue)];
        }

        var all = new List<Candidate>();
        foreach (var other in _commands.Values.Where(c => !ReferenceEquals(c, mine) && c.Application is not null && now - c.At <= SessionLifetime))
        {
            all.Add(new Candidate(other.Application!, other.WindowId, other.StartedAt, long.MaxValue));
        }

        foreach (var p in _published.Where(p => now - p.At <= SessionLifetime))
        {
            all.Add(new Candidate(p.Application, p.WindowId, p.StartedAt, p.CompletedAt));
        }

        var current = all.Where(c => !all.Any(q => q.StartedAt > c.CompletedAt)).ToList();
        return [.. current.GroupBy(c => ApplicationCatalog.Normalize(c.Application)).Select(g => g.OrderByDescending(c => c.StartedAt).First())];
    }

    /// <summary>
    /// The single application a missing target would mean for the current command, or null if there is none or it is ambiguous. Lets a
    /// follow-up wait for an application another command is still opening.
    /// </summary>
    public string? ImpliedApplication()
    {
        lock (_gate)
        {
            return CurrentCommand() is { } mine && ImpliedCandidates(mine) is [{ } only] ? only.Application : null;
        }
    }

    /// <summary>The real desktop of this machine, shared by the process so the tools and the protected runtime see the same session.</summary>
    public static DesktopControl Default { get; } = new(
        new Win32WindowSystem(), new UiaAutomation(), new SystemProcessOperations(), ApplicationCatalog.Default, Environment.ProcessId, TimeProvider.System,
        windowReadyWait: TimeSpan.FromSeconds(8));

    /// <summary>
    /// After an application was started: waits (without blocking a thread) until it shows a window, or the wait runs out. Lets the next step
    /// of the same command, which needs that window, start when it is really there. False if no window appeared in time.
    /// </summary>
    public async Task<bool> WaitForWindowAsync(string application, string? catalogId, IReadOnlySet<int>? knownPids, CancellationToken cancellationToken)
    {
        var limit = windowReadyWait ?? TimeSpan.Zero;
        var wanted = ApplicationCatalog.Normalize(application);
        var app = catalogId is null ? null : catalog.ById(catalogId);
        var started = Environment.TickCount64;
        while (true)
        {
            var all = Windows();
            if (all.Any(w => ApplicationCatalog.Normalize(w.Application) == wanted) || (app is not null && WindowsOfCatalogApp(all, app).Count > 0)
                || (knownPids is not null && all.Any(w => !knownPids.Contains(w.Pid))))
            {
                return true;
            }

            if (Environment.TickCount64 - started >= limit.TotalMilliseconds)
            {
                return false;
            }

            await Task.Delay(250, cancellationToken);
        }
    }

    /// <summary>The per-application turn-taking for everything that changes this desktop (see <see cref="ResourceLocks"/>).</summary>
    public Jarvis.Infrastructure.Runtime.ResourceLocks Locks { get; } = new();

    public IReadOnlyList<WindowInfo> Windows()
    {
        var foreground = windows.Foreground();
        var names = processes.Snapshot().GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First().Name);
        var apps = catalog.Search(string.Empty, int.MaxValue);
        var result = new List<WindowInfo>();
        foreach (var native in windows.Enumerate())
        {
            if (!Eligible(native))
            {
                continue;
            }

            var process = names.TryGetValue(native.Pid, out var name) ? name : "unknown";
            if (IsNeverAutomated(native, process))
            {
                continue;
            }

            var (application, applicationId) = Associate(process, native.Title, apps);
            result.Add(new WindowInfo(
                WindowId(native), native.Handle, native.Pid, process, application, applicationId, Clip(native.Title), native.State, native.Handle == foreground));
        }

        return result;
    }

    public WindowInfo? WindowById(string? id) =>
        id is not null && WindowIdPattern().IsMatch(id) ? Windows().FirstOrDefault(w => w.Id == id) : null;

    public IReadOnlyList<(string Application, string? ApplicationId, int Windows)> Applications() =>
        [.. Windows().GroupBy(w => w.Application).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.First().ApplicationId, g.Count())).Take(MaxApplicationsListed)];

    public WindowInfo? Active() => Windows().FirstOrDefault(w => w.Active);

    /// <summary>
    /// Turns what the model said (an application name, a window id, or nothing) into exactly one current window, or says why not.
    /// Nothing means "the window we were just talking about", only while that is recent and still there.
    /// </summary>
    public WindowResolution Resolve(string? target)
    {
        var all = Windows();
        if (string.IsNullOrWhiteSpace(target))
        {
            Candidate? implied = null;
            lock (_gate)
            {
                if (CurrentCommand() is { } mine)
                {
                    var candidates = ImpliedCandidates(mine);
                    if (candidates.Count > 1)
                    {
                        return new WindowResolution.AmbiguousApplications([.. candidates.Select(c => c.Application)]);
                    }

                    if (candidates.Count == 1)
                    {
                        implied = candidates[0];
                    }
                    else
                    {
                        return new WindowResolution.NotFound("Tell me which application or window you mean.");
                    }
                }
            }

            if (implied is { } chosen)
            {
                // The window it names, if it is still there; otherwise the application by name (stale windows are never trusted).
                return chosen.WindowId is not null && all.FirstOrDefault(w => w.Id == chosen.WindowId) is { } window
                    ? Remember(new WindowResolution.Unique(window))
                    : Resolve(chosen.Application);
            }

            lock (_gate)
            {
                if (_currentWindowId is not null && time.GetUtcNow() - _currentAt <= SessionLifetime
                    && all.FirstOrDefault(w => w.Id == _currentWindowId) is { } current)
                {
                    return new WindowResolution.Unique(current);
                }
            }

            return new WindowResolution.NotFound("Tell me which application or window you mean.");
        }

        var query = target.Trim();
        if (query.StartsWith("win-", StringComparison.Ordinal))
        {
            return all.FirstOrDefault(w => w.Id == query) is { } byId
                ? Remember(new WindowResolution.Unique(byId))
                : new WindowResolution.NotFound("I couldn't find that window; it may have been closed.");
        }

        if (ApplicationCatalog.LooksLikePathOrCommand(query))
        {
            return new WindowResolution.NotFound("I couldn't find that application.");
        }

        List<WindowInfo> matches;
        switch (catalog.Resolve(query))
        {
            case AppResolution.Unique unique:
                matches = WindowsOfCatalogApp(all, unique.App);
                if (matches.Count == 0)
                {
                    return new WindowResolution.NotFound($"{unique.App.DisplayName} has no window open.");
                }

                break;
            case AppResolution.Ambiguous ambiguous:
                return new WindowResolution.AmbiguousApplications([.. ambiguous.Candidates.Select(c => c.DisplayName)]);
            case AppResolution.Restricted:
                return new WindowResolution.Restricted();
            default:
                var normalized = ApplicationCatalog.Normalize(query);
                matches = normalized.Length < 3
                    ? []
                    : [.. all.Where(w => ApplicationCatalog.Normalize(w.ProcessName) == normalized
                                         || ApplicationCatalog.Normalize(w.Application).Contains(normalized, StringComparison.Ordinal)
                                         || ApplicationCatalog.Normalize(w.Title).Contains(normalized, StringComparison.Ordinal))];
                if (matches.Count == 0)
                {
                    return new WindowResolution.NotFound($"I couldn't find an open window for '{Clip(query)}'.");
                }

                break;
        }

        if (matches.Select(w => w.Application).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
        {
            return new WindowResolution.AmbiguousApplications([.. matches.Select(w => w.Application).Distinct(StringComparer.OrdinalIgnoreCase).Take(5)]);
        }

        return matches.Count == 1
            ? Remember(new WindowResolution.Unique(matches[0]))
            : new WindowResolution.AmbiguousWindows([.. matches.Take(MaxWindowsListed)]);
    }

    /// <summary>
    /// The windows of one catalog application. The same program can appear in the catalog twice under different names (for example a
    /// localized Start-menu entry and a built-in one), so entries that share a process are treated as the same application.
    /// </summary>
    private List<WindowInfo> WindowsOfCatalogApp(IReadOnlyList<WindowInfo> all, AppEntry app)
    {
        var found = all.Where(w => w.ApplicationId == app.Id || app.ProcessHints.Contains(w.ProcessName, StringComparer.OrdinalIgnoreCase)).ToList();
        if (found.Count > 0)
        {
            return found;
        }

        // A window's label may be another name of the same application (for example its localized name): ask the catalog what that name means.
        var byLabel = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        return [.. all.Where(w =>
        {
            if (!byLabel.TryGetValue(w.Application, out var same))
            {
                same = catalog.Resolve(w.Application) is AppResolution.Unique other && other.App.Id == app.Id;
                byLabel[w.Application] = same;
            }

            return same;
        })];
    }

    /// <summary>All current windows of one application, by the application's display name.</summary>
    public IReadOnlyList<WindowInfo> WindowsOfApplication(string application) =>
        [.. Windows().Where(w => string.Equals(w.Application, application, StringComparison.OrdinalIgnoreCase))];

    public WindowResolution.Unique Remember(WindowResolution.Unique unique)
    {
        lock (_gate)
        {
            if (CurrentCommand() is { } mine)
            {
                mine.Application = unique.Window.Application;
                mine.WindowId = unique.Window.Id;
                mine.Confirmed = true;
                mine.At = time.GetUtcNow();
                return unique;
            }

            _currentWindowId = unique.Window.Id;
            _currentAt = time.GetUtcNow();
        }

        return unique;
    }

    /// <summary>Forgets every remembered element list. The protected runtime does this right before it checks and acts, so it always reads the live window.</summary>
    public void InvalidateElements()
    {
        lock (_cacheGate)
        {
            _elementCache.Clear();
        }
    }

    /// <summary>
    /// The window's accessible elements. Reading a large window takes seconds, so a very recent result is reused for the read-only
    /// steps of one request; it is never reused by the enforcement point (see <see cref="InvalidateElements"/>).
    /// </summary>
    public IReadOnlyList<UiElementInfo> Elements(WindowInfo window)
    {
        var lifetime = elementCacheLifetime ?? DefaultElementCacheLifetime;
        var now = Environment.TickCount64;
        if (lifetime > TimeSpan.Zero)
        {
            lock (_cacheGate)
            {
                if (_elementCache.TryGetValue(window.Id, out var cached) && now - cached.At < lifetime.TotalMilliseconds)
                {
                    return cached.Elements;
                }
            }
        }

        var read = ReadElements(window);
        if (lifetime > TimeSpan.Zero)
        {
            lock (_cacheGate)
            {
                _elementCache[window.Id] = (Environment.TickCount64, read);
            }
        }

        return read;
    }

    // Some toolkits (observed: VLC/Qt, 13-30 s) answer cross-process UI Automation calls very slowly, and a blocked call cannot be cancelled.
    // So a read gets a time limit and then is abandoned, but abandoning is bounded: a window whose read is still running is never read again
    // until that call returns, a window that timed out is not retried for a cool-down, and only a few abandoned reads may exist at all.
    // Beyond those limits a read fails fast and the window is reported as exposing nothing. No thread is ever aborted.
    private static readonly TimeSpan DefaultReadLimit = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DefaultSlowWindowCoolDown = TimeSpan.FromSeconds(60);
    private readonly Dictionary<long, Task> _stuckReads = [];
    private readonly Dictionary<long, long> _slowUntil = [];

    /// <summary>How many abandoned UI reads are still running right now.</summary>
    public int StuckReads
    {
        get
        {
            lock (_cacheGate)
            {
                ForgetFinishedReads();
                return _stuckReads.Count;
            }
        }
    }

    private void ForgetFinishedReads()
    {
        foreach (var finished in _stuckReads.Where(p => p.Value.IsCompleted).Select(p => p.Key).ToList())
        {
            _stuckReads.Remove(finished);
        }
    }

    /// <summary>Reads a window's elements within the limits above. <c>TimedOut</c> is true when the window was too slow or is being skipped.</summary>
    private (IReadOnlyList<RawUiElement> Raw, bool TimedOut) Describe(long handle)
    {
        lock (_cacheGate)
        {
            ForgetFinishedReads();
            if (_stuckReads.ContainsKey(handle) || _stuckReads.Count >= maxStuckReads
                || (_slowUntil.TryGetValue(handle, out var until) && Environment.TickCount64 < until))
            {
                return ([], true);
            }
        }

        // A dedicated thread: an abandoned read must never occupy (or wait for) a thread-pool thread.
        var task = Task.Factory.StartNew(() => ui.Describe(handle, MaxNodes), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            if (task.Wait(readLimit ?? DefaultReadLimit))
            {
                return (task.Result, false);
            }
        }
        catch (AggregateException)
        {
            return ([], false);
        }

        lock (_cacheGate)
        {
            _stuckReads[handle] = task;
            _slowUntil[handle] = Environment.TickCount64 + (long)(slowWindowCoolDown ?? DefaultSlowWindowCoolDown).TotalMilliseconds;
        }

        return ([], true);
    }

    private IReadOnlyList<UiElementInfo> ReadElements(WindowInfo window)
    {
        var (raw, timedOut) = Describe(window.Handle);
        if (!timedOut && raw.Count <= SparseTreeThreshold && (accessibilityWarmUp ?? DefaultAccessibilityWarmUp) is { } wait && wait > TimeSpan.Zero)
        {
            // Chromium and Electron apps only build their accessibility tree once a client asks for it: give them a moment and look again, once.
            Thread.Sleep(wait);
            raw = Describe(window.Handle).Raw;
        }

        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var windowPart = window.Id[4..];
        var result = new List<UiElementInfo>(raw.Count);
        foreach (var element in raw)
        {
            var signature = $"{element.ControlType}|{ApplicationCatalog.Normalize(element.Name)}|{element.AutomationId}";
            ordinals[signature] = ordinals.TryGetValue(signature, out var seen) ? seen + 1 : 0;
            result.Add(new UiElementInfo(
                $"el-{windowPart}-{Hex(signature + "#" + ordinals[signature], 8)}", window.Id, element.Name, element.ControlType, element.AutomationId,
                element.Enabled, element.Offscreen, element.IsPassword, element.IsReadOnly, element.Patterns, element.Context, element.Key, element.Range));
        }

        return result;
    }

    /// <summary>Looks the element up again right now. The same id only resolves while the same window still has the same element.</summary>
    public ElementResolution ResolveElement(string? elementId)
    {
        var match = ElementIdPattern().Match(elementId ?? string.Empty);
        if (!match.Success)
        {
            return new ElementResolution.Stale();
        }

        var window = Windows().FirstOrDefault(w => w.Id == "win-" + match.Groups[1].Value);
        if (window is null)
        {
            return new ElementResolution.WindowGone();
        }

        return Elements(window).FirstOrDefault(e => e.Id == elementId) is { } element
            ? new ElementResolution.Found(window, element)
            : new ElementResolution.Stale();
    }

    /// <summary>
    /// Finds exactly one control, either by its element id or by its accessible name inside a window. Names match deterministically:
    /// an exact normalized name first, then a bounded "contains" match. Several candidates are returned as a shortlist and nothing
    /// is chosen for the caller. Only controls that fit the purpose (operable, or an editable field) and are on screen are considered.
    /// </summary>
    public ElementLookup FindElement(string? elementId, string? target, string? name, string? type, ElementPurpose purpose, string? direction = null)
    {
        if (!string.IsNullOrWhiteSpace(elementId))
        {
            return ResolveElement(elementId) switch
            {
                ElementResolution.Found found => new ElementLookup.Found(found.Window, found.Element),
                ElementResolution.WindowGone => new ElementLookup.NotFound("That window isn't open anymore. Look at the window again."),
                _ => new ElementLookup.NotFound("That control isn't available right now (the window changed). Inspect the window again."),
            };
        }

        var wanted = ApplicationCatalog.Normalize(name ?? string.Empty);
        if (wanted.Length == 0 && purpose != ElementPurpose.Scroll)
        {
            return new ElementLookup.NotFound("Tell me which control: pass its element id, or its name together with the window.");
        }

        var resolution = Resolve(target);
        if (resolution is not WindowResolution.Unique unique)
        {
            return new ElementLookup.WindowProblem(resolution);
        }

        if (wanted.Length == 0)
        {
            // Scrolling a view without naming it: the first scrollable view in tree order is the window's main one. Scrolling only changes
            // what is shown, so choosing it is harmless; naming a container or an element is always possible.
            // Documents and lists are the real content views; panes and groups come after them; text, bars and the like are never chosen.
            var views = Elements(unique.Window)
                .Where(e => !e.Offscreen && e.Enabled && Fits(e, purpose, direction) && ViewRank(e.ControlType) < int.MaxValue)
                .OrderBy(e => ViewRank(e.ControlType))
                .ToList();
            return views.Count > 0
                ? new ElementLookup.Found(unique.Window, views[0])
                : new ElementLookup.NotFound($"{unique.Window.Application} doesn't expose a scrollable view{(string.IsNullOrEmpty(direction) ? string.Empty : " in that direction")}.");
        }

        var pool = Elements(unique.Window)
            .Where(e => !e.Offscreen && e.Name.Length > 0 && Fits(e, purpose, direction) && (string.IsNullOrEmpty(type) || ControlTypeMatches(e.ControlType, type)))
            .Select(e => (Element: e, Name: ApplicationCatalog.Normalize(e.Name)))
            .ToList();

        foreach (var matches in new[]
                 {
                     pool.Where(x => x.Name == wanted).Select(x => x.Element).ToList(),
                     wanted.Length >= 2 ? pool.Where(x => x.Name.Contains(wanted, StringComparison.Ordinal)).Select(x => x.Element).ToList() : [],
                 })
        {
            if (matches.Count == 1)
            {
                return new ElementLookup.Found(unique.Window, matches[0]);
            }

            if (matches.Count > 1)
            {
                return new ElementLookup.Ambiguous(unique.Window, [.. matches.Take(5)]);
            }
        }

        if (purpose == ElementPurpose.Scroll && !string.IsNullOrEmpty(direction)
            && Elements(unique.Window).Any(e => !e.Offscreen && e.Name.Length > 0 && e.Patterns.HasFlag(UiPatterns.Scroll) && ApplicationCatalog.Normalize(e.Name).Contains(wanted, StringComparison.Ordinal)))
        {
            return new ElementLookup.NotFound($"'{Clip(name ?? string.Empty)}' in {unique.Window.Application} can't scroll {direction}.");
        }

        return new ElementLookup.NotFound(
            $"I couldn't find a control named '{Clip(name ?? string.Empty)}' in {unique.Window.Application}. The application may not expose it to automation.");
    }

    private static int ViewRank(string controlType) => controlType switch
    {
        "Document" => 0,
        "List" or "Tree" or "Table" or "DataGrid" => 1,
        "Pane" or "Group" or "Custom" or "Window" => 2,
        _ => int.MaxValue,
    };

    private static bool Fits(UiElementInfo e, ElementPurpose purpose, string? direction = null) => purpose switch
    {
        ElementPurpose.Operate => e.PrimaryOperation is not null,
        ElementPurpose.Text => e.Patterns.HasFlag(UiPatterns.Value),
        ElementPurpose.Scroll => e.Patterns.HasFlag(UiPatterns.Scroll)
            && (direction is "left" or "right" ? e.Patterns.HasFlag(UiPatterns.ScrollHorizontal) : e.Patterns.HasFlag(UiPatterns.ScrollVertical)),
        ElementPurpose.ScrollIntoView => e.Patterns.HasFlag(UiPatterns.ScrollItem),
        ElementPurpose.Range => e.Patterns.HasFlag(UiPatterns.RangeValue) && e.Range is { ReadOnly: false },
        _ => false,
    };

    /// <summary>Whether a UI Automation control type is what the owner called it ("button", "tab", "edit"...).</summary>
    public static bool ControlTypeMatches(string controlType, string wanted)
    {
        var w = wanted.Trim().ToLowerInvariant();
        var c = controlType.ToLowerInvariant();
        return w switch
        {
            "button" => c is "button" or "splitbutton",
            "edit" or "text" or "field" or "input" => c is "edit" or "document" or "combobox",
            "tab" => c is "tabitem" or "tab",
            "item" => c is "listitem" or "treeitem" or "dataitem" or "menuitem",
            "checkbox" => c is "checkbox" or "radiobutton",
            "link" => c == "hyperlink",
            "menu" => c is "menuitem" or "menu" or "menubar",
            _ => c == w,
        };
    }

    /// <summary>
    /// What a window that would not close is waiting on, in the dialog's own words: the text of a dialog window that belongs to the same
    /// process, or of a confirmation shown inside the window itself. Null if nothing identifiable is found. It only reads; it never answers.
    /// </summary>
    public string? BlockingDialog(WindowInfo window)
    {
        foreach (var dialog in windows.Enumerate().Where(w => w.Pid == window.Pid && w.Handle != window.Handle && w.Visible && !w.Cloaked && (w.HasOwner || w.ClassName == "#32770")))
        {
            var text = PromptIn(Describe(dialog.Handle).Raw, dialog.Title);
            if (text is not null)
            {
                return text;
            }
        }

        return PromptIn(Describe(window.Handle).Raw, null);
    }

    private static string? PromptIn(IReadOnlyList<RawUiElement> elements, string? title)
    {
        // A confirmation question is a text element that asks something; its own wording is the useful part, nothing else is reported.
        var question = elements.FirstOrDefault(e => e.ControlType == "Text" && (e.Name.Contains('?') || e.Name.Contains('؟')) && !e.Offscreen)
                       ?? elements.FirstOrDefault(e => e.ControlType == "Text" && e.Context.Contains("dialog", StringComparison.OrdinalIgnoreCase) && e.Name.Length > 0);
        if (question is not null)
        {
            return Clip(question.Name);
        }

        return string.IsNullOrWhiteSpace(title) ? null : Clip(title);
    }

    public DesktopOutcome Focus(string windowId) => OnWindow(windowId, w => windows.Focus(w.Handle));

    public DesktopOutcome Minimize(string windowId) => OnWindow(windowId, w => windows.Minimize(w.Handle));

    public DesktopOutcome Maximize(string windowId) => OnWindow(windowId, w => windows.Maximize(w.Handle));

    public DesktopOutcome Restore(string windowId) => OnWindow(windowId, w => windows.Restore(w.Handle));

    /// <summary>Asks one window to close the normal way and waits briefly. If it stays open nothing else is done.</summary>
    public DesktopOutcome Close(string windowId)
    {
        var window = WindowById(windowId);
        if (window is null)
        {
            return DesktopOutcome.TargetGone;
        }

        windows.RequestClose(window.Handle);
        return WaitUntilGone([window.Id]) ? DesktopOutcome.Done : DesktopOutcome.StillOpen;
    }

    /// <summary>Asks every window of the application to close, but only if it still has exactly the count the owner approved.</summary>
    public DesktopOutcome CloseAll(string application, int expectedCount)
    {
        var targets = WindowsOfApplication(application);
        if (targets.Count == 0 || targets.Count != expectedCount)
        {
            return DesktopOutcome.TargetGone;
        }

        foreach (var window in targets)
        {
            windows.RequestClose(window.Handle);
        }

        return WaitUntilGone([.. targets.Select(t => t.Id)]) ? DesktopOutcome.Done : DesktopOutcome.StillOpen;
    }

    public DesktopOutcome Operate(string elementId, UiOperation operation, string? text)
    {
        if (ResolveElement(elementId) is not ElementResolution.Found found)
        {
            return DesktopOutcome.TargetGone;
        }

        var needed = operation switch
        {
            UiOperation.SetText => UiPatterns.Value,
            UiOperation.Scroll => UiPatterns.Scroll,
            UiOperation.ScrollIntoView => UiPatterns.ScrollItem,
            UiOperation.SetRange => UiPatterns.RangeValue,
            _ => UiPatterns.None,
        };
        if (!found.Element.Patterns.HasFlag(needed) || (operation == UiOperation.SetRange && found.Element.Range is not { ReadOnly: false }))
        {
            return DesktopOutcome.NotAvailable;
        }

        var outcome = ui.Perform(found.Window.Handle, found.Element.ToRaw(), operation, text);
        InvalidateElements();
        Remember(new WindowResolution.Unique(found.Window));
        return outcome switch
        {
            UiOutcome.Done => DesktopOutcome.Done,
            UiOutcome.NotAvailable => DesktopOutcome.NotAvailable,
            _ => DesktopOutcome.Failed,
        };
    }

    private DesktopOutcome OnWindow(string windowId, Func<WindowInfo, bool> operation)
    {
        var window = WindowById(windowId);
        if (window is null)
        {
            return DesktopOutcome.TargetGone;
        }

        if (!operation(window))
        {
            return DesktopOutcome.Failed;
        }

        Remember(new WindowResolution.Unique(window));
        return DesktopOutcome.Done;
    }

    private bool WaitUntilGone(IReadOnlyList<string> ids)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var current = Windows().Select(w => w.Id).ToHashSet();
            if (!ids.Any(current.Contains))
            {
                return true;
            }

            Thread.Sleep(100);
        }

        return false;
    }

    private static bool Eligible(NativeWindow w) =>
        w.Visible && !w.Cloaked && !w.ToolWindow && !w.HasOwner
        && !string.IsNullOrWhiteSpace(w.Title)
        && (w.State == WindowState.Minimized || (w.Width > 0 && w.Height > 0))
        && !IgnoredClasses.Contains(w.ClassName);

    private bool IsNeverAutomated(NativeWindow w, string process)
    {
        if (w.Pid == ownProcessId || NeverAutomated.Contains(process))
        {
            return true;
        }

        // The desktop shell owns the taskbar and many helper windows; only real File Explorer folder windows are ordinary windows.
        if (process.Equals("explorer", StringComparison.OrdinalIgnoreCase) && w.ClassName != "CabinetWClass")
        {
            return true;
        }

        var title = w.Title.ToLowerInvariant();
        return NeverAutomatedTitles.Any(title.Contains);
    }

    private static (string Application, string? ApplicationId) Associate(string process, string title, IReadOnlyList<AppEntry> apps)
    {
        var byProcess = apps.FirstOrDefault(a => a.ProcessHints.Contains(process, StringComparer.OrdinalIgnoreCase));
        if (byProcess is not null)
        {
            return (byProcess.DisplayName, byProcess.Id);
        }

        // Packaged apps show their windows through a host process; the title is then the best clue.
        if (process.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            var normalizedTitle = ApplicationCatalog.Normalize(title);
            var byTitle = apps.FirstOrDefault(a => ApplicationCatalog.Normalize(a.DisplayName) is { Length: >= 4 } n && normalizedTitle.Contains(n, StringComparison.Ordinal));
            if (byTitle is not null)
            {
                return (byTitle.DisplayName, byTitle.Id);
            }
        }

        return (process, null);
    }

    private static string WindowId(NativeWindow w) => "win-" + Hex($"{w.Handle}:{w.Pid}", 8);

    private static string Hex(string text, int length) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..length].ToLowerInvariant();

    private static string Clip(string text) => text.Length <= MaxTitleLength ? text : text[..MaxTitleLength] + "…";

    [GeneratedRegex("^win-[0-9a-f]{8}$")]
    private static partial Regex WindowIdPattern();

    [GeneratedRegex("^el-([0-9a-f]{8})-[0-9a-f]{8}$")]
    private static partial Regex ElementIdPattern();
}
