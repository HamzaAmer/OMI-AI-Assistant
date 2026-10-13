using Jarvis.Brain;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.Runtime;

namespace Jarvis.Infrastructure.Windows;

/// <summary>
/// The window and UI tools. Read-only tools inspect windows and accessible controls and return small, bounded results with opaque ids
/// (never a native handle, process id, automation id or coordinate). Window arrangement is low-risk; closing needs the owner; operating
/// a control or typing is classified from the control itself by <see cref="ActionClassifier"/>. These tools never touch Windows: the
/// action tools hand the exact call to the protected executor, and the checks that run first here change nothing. Descriptions are kept
/// short on purpose: they travel with every model request.
/// </summary>
public static class DesktopTools
{
    private static readonly ToolParameter Target = new(
        "target", "Application name or window id. Omit for the window just used.", ToolParameterKind.String, false, 64);

    private static readonly ToolParameter ElementId = new(
        "element", "Element id from inspect_window_ui / find_ui_element. Or use target + name instead.", ToolParameterKind.String, false, 40);

    private static readonly ToolParameter ControlName = new(
        "name", "The control's visible name, for example Settings or Play. Used with target when no element id is given.", ToolParameterKind.String, false, 64);

    public static IEnumerable<ToolDefinition> Create(
        DesktopControl desktop, ActionClassifier classifier, IApplicationCatalog catalog, IReversibleActionExecutor actions)
    {
        yield return new ToolDefinition(
            WindowsTools.ListOpenApplications,
            "Applications that have a window open now, with window counts.",
            [],
            ToolSafety.ReadOnlySafe,
            (_, _) =>
            {
                var apps = desktop.Applications();
                return Task.FromResult(ToolResult.Ok(new { count = apps.Count, applications = apps.Select(a => new { name = a.Application, windows = a.Windows }).ToArray() }));
            },
            _ => "List open applications");

        yield return new ToolDefinition(
            WindowsTools.ListApplicationWindows,
            "Open windows of one application (title, id, state). No target lists all.",
            [Target],
            ToolSafety.ReadOnlySafe,
            (args, _) =>
            {
                var query = args.GetString("target");
                IReadOnlyList<WindowInfo> list;
                if (string.IsNullOrWhiteSpace(query))
                {
                    list = desktop.Windows();
                }
                else
                {
                    switch (desktop.Resolve(query))
                    {
                        case WindowResolution.Unique unique:
                            list = [unique.Window];
                            break;
                        case WindowResolution.AmbiguousWindows many:
                            list = many.Windows;
                            break;
                        case var other:
                            return Task.FromResult(WindowRefusal(other)!);
                    }
                }

                return Task.FromResult(ToolResult.Ok(new { count = list.Count, windows = list.Take(DesktopControl.MaxWindowsListed).Select(Describe).ToArray() }));
            },
            args => $"List the windows of '{args.GetString("target")}'");

        yield return new ToolDefinition(
            WindowsTools.GetActiveWindow,
            "The window the owner is using now.",
            [],
            ToolSafety.ReadOnlySafe,
            (_, _) => Task.FromResult(desktop.Active() is { } active
                ? ToolResult.Ok(Describe(active))
                : ToolResult.Error("The active window is a protected or system surface (or there is none), so I can't describe it.")),
            _ => "Get the active window");

        yield return new ToolDefinition(
            WindowsTools.GetWindowInfo,
            "One window's application, title, state and whether it is active.",
            [Target],
            ToolSafety.ReadOnlySafe,
            (args, _) =>
            {
                var resolution = desktop.Resolve(args.GetString("target"));
                return Task.FromResult(resolution is WindowResolution.Unique unique ? ToolResult.Ok(Describe(unique.Window)) : WindowRefusal(resolution)!);
            },
            args => $"Get window info for '{args.GetString("target")}'");

        yield return new ToolDefinition(
            WindowsTools.InspectWindowUi,
            "Accessible controls of a window (max 20, with ids). Optional query filters by name. Some apps expose few or none.",
            [Target, new ToolParameter("query", "Part of a control's name.", ToolParameterKind.String, false, 64)],
            ToolSafety.ReadOnlySafe,
            (args, _) => Task.FromResult(Inspect(desktop, args.GetString("target"), args.GetString("query"), null)),
            args => $"Inspect the controls of '{args.GetString("target")}'");

        yield return new ToolDefinition(
            WindowsTools.FindUiElement,
            "Find controls by name (and optional type: button, edit, tab, item, checkbox, link, menu). Several matches: ask, don't guess.",
            [Target, new ToolParameter("query", "The control's name.", ToolParameterKind.String, true, 64),
                new ToolParameter("type", "Optional control type.", ToolParameterKind.String, false, 16)],
            ToolSafety.ReadOnlySafe,
            (args, _) => Task.FromResult(Inspect(desktop, args.GetString("target"), args.GetString("query"), args.GetString("type"))),
            args => $"Find '{args.GetString("query")}' in '{args.GetString("target")}'");

        foreach (var (name, text, verb) in new[]
                 {
                     (WindowsTools.FocusWindow, "Bring a window to the front (restores it if minimized).", "Bring {0} to the front"),
                     (WindowsTools.MinimizeWindow, "Minimize a window.", "Minimize {0}"),
                     (WindowsTools.MaximizeWindow, "Maximize a window.", "Maximize {0}"),
                     (WindowsTools.RestoreWindow, "Restore a window to normal size.", "Restore {0}"),
                 })
        {
            var toolName = name;
            var template = verb;
            yield return new ToolDefinition(
                toolName,
                text + " No approval needed. Several windows: it lists them, ask which.",
                [Target],
                ToolSafety.LowRiskAction,
                (args, ct) => actions.ExecuteAsync(toolName, args, ct),
                args => string.Format(template, ApplicationOf(desktop, args.GetString("target"))),
                (args, ct) => Grace(desktop, args.GetString("target"), () => WindowRefusal(desktop.Resolve(args.GetString("target"))), ct));
        }

        yield return new ToolDefinition(
            WindowsTools.CloseApplication,
            "Close a window the normal way (the app handles unsaved work; never forced). Needs owner approval. Several windows: ask which; scope 'all' + exact count only if the owner asked for all.",
            [new ToolParameter("target", "Application name or window id.", ToolParameterKind.String, true, 64),
                new ToolParameter("scope", "Only 'all'.", ToolParameterKind.String, false, 8),
                new ToolParameter("count", "With scope all: the current window count.", ToolParameterKind.Integer, false, Min: 2, Max: 50)],
            ToolSafety.ReversibleAction,
            (args, ct) => actions.ExecuteAsync(WindowsTools.CloseApplication, args, ct),
            args => DescribeClose(desktop, args),
            (args, ct) => Grace(desktop, args.GetString("target"), () => CloseRefusal(desktop, args), ct));

        yield return new ToolDefinition(
            WindowsTools.InvokeUiElement,
            "Press/toggle/select/expand one control, by element id or by name + target. Navigation and media run directly; anything that could send, buy, save, delete or change something needs owner approval.",
            [ElementId, Target, ControlName],
            ToolSafety.ReversibleAction,
            (args, ct) => actions.ExecuteAsync(WindowsTools.InvokeUiElement, args, ct),
            args => DescribeElement(desktop, WindowsTools.InvokeUiElement, args, "Press"),
            (args, ct) => Grace(desktop, args.GetString("target"), () => ElementRefusal(WindowsTools.InvokeUiElement, args, catalog, desktop, classifier), ct),
            args => SafetyOf(WindowsTools.InvokeUiElement, args, catalog, desktop, classifier));

        yield return new ToolDefinition(
            WindowsTools.SetUiText,
            "Type into one text field, by element id or by name + target. Search/filter fields run directly; other fields need owner approval; password and terminal fields are refused. Never presses Enter/Send.",
            [ElementId, Target, ControlName, new ToolParameter("text", "The text.", ToolParameterKind.String, true, LocalCapabilityInvocation.MaxTextLength)],
            ToolSafety.ReversibleAction,
            (args, ct) => actions.ExecuteAsync(WindowsTools.SetUiText, args, ct),
            args => DescribeElement(desktop, WindowsTools.SetUiText, args, "Type", args.GetString("text")),
            (args, ct) => Grace(desktop, args.GetString("target"), () => ElementRefusal(WindowsTools.SetUiText, args, catalog, desktop, classifier), ct),
            args => SafetyOf(WindowsTools.SetUiText, args, catalog, desktop, classifier));

        yield return new ToolDefinition(
            WindowsTools.ScrollUi,
            "Scroll a view (up/down/left/right) or bring a named item into view (into_view). Omit element/name to scroll the window's main view. No approval needed.",
            [ElementId, Target, ControlName,
                new ToolParameter("direction", "up, down, left, right or into_view.", ToolParameterKind.String, true, 10),
                new ToolParameter("amount", "small or large (default large).", ToolParameterKind.String, false, 5)],
            ToolSafety.ReversibleAction,
            (args, ct) => actions.ExecuteAsync(WindowsTools.ScrollUi, args, ct),
            args => DescribeElement(desktop, WindowsTools.ScrollUi, args, "Scroll"),
            (args, ct) => Grace(desktop, args.GetString("target"), () => ElementRefusal(WindowsTools.ScrollUi, args, catalog, desktop, classifier), ct),
            args => SafetyOf(WindowsTools.ScrollUi, args, catalog, desktop, classifier));

        yield return new ToolDefinition(
            WindowsTools.SetUiRange,
            "Set a slider (for example volume or zoom) to a percentage of its range. See its range in inspect_window_ui. Volume and zoom run directly; other sliders need owner approval; sensitive ones are refused.",
            [ElementId, Target, ControlName, new ToolParameter("percent", "0 to 100, as a share of the slider's range.", ToolParameterKind.Integer, true, Min: 0, Max: 100)],
            ToolSafety.ReversibleAction,
            (args, ct) => actions.ExecuteAsync(WindowsTools.SetUiRange, args, ct),
            args => DescribeElement(desktop, WindowsTools.SetUiRange, args, "Set", args.GetInt("percent")?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (args, ct) => Grace(desktop, args.GetString("target"), () => ElementRefusal(WindowsTools.SetUiRange, args, catalog, desktop, classifier), ct),
            args => SafetyOf(WindowsTools.SetUiRange, args, catalog, desktop, classifier));
    }

    /// <summary>
    /// Checks a target and, if the application is not there yet because another command is starting it right now, waits (bounded) for that
    /// command to finish and checks again. This is how "open Spotify" followed at once by "maximize it" works without guessing.
    /// </summary>
    private static async Task<ToolResult?> Grace(DesktopControl desktop, string? target, Func<ToolResult?> check, CancellationToken cancellationToken)
    {
        var refusal = check();
        if (refusal is null || (target is not null && target.StartsWith("win-", StringComparison.Ordinal)))
        {
            return refusal;
        }

        // No target given: the application another command is opening right now, if there is exactly one.
        target = string.IsNullOrWhiteSpace(target) ? desktop.ImpliedApplication() : target;
        if (string.IsNullOrWhiteSpace(target))
        {
            return refusal;
        }

        await desktop.Locks.WaitIfBusyAsync("app:" + ApplicationCatalog.Normalize(target), TimeSpan.FromSeconds(15), cancellationToken);
        return check();
    }

    /// <summary>Why the target of a protected window or UI call cannot be used, in plain language, or null if it resolves.</summary>
    public static ToolResult? TargetRefusal(string toolName, ToolArguments arguments, IApplicationCatalog catalog, DesktopControl desktop) => toolName switch
    {
        WindowsTools.OpenApplication => WindowsTools.OpenRefusal(catalog.Resolve(arguments.GetString("name")), arguments.GetString("name")),
        WindowsTools.FocusWindow or WindowsTools.MinimizeWindow or WindowsTools.MaximizeWindow or WindowsTools.RestoreWindow =>
            WindowRefusal(desktop.Resolve(arguments.GetString("target"))),
        WindowsTools.CloseApplication => CloseRefusal(desktop, arguments),
        WindowsTools.InvokeUiElement or WindowsTools.SetUiText or WindowsTools.ScrollUi or WindowsTools.SetUiRange =>
            ElementRefusal(toolName, arguments, catalog, desktop, new ActionClassifier(catalog, desktop)),
        _ => null,
    };

    public static ToolResult? WindowRefusal(WindowResolution resolution) => resolution switch
    {
        WindowResolution.Unique => null,
        WindowResolution.AmbiguousWindows many => ToolResult.Error(
            $"There are {many.Windows.Count} matching windows: {string.Join("; ", many.Windows.Take(5).Select(w => $"'{w.Title}' (id {w.Id})"))}. Nothing was done. Ask the owner which one and pass its window id as the target."),
        WindowResolution.AmbiguousApplications apps => ToolResult.Error($"Several applications match: {string.Join(", ", apps.Names)}. Nothing was done. Ask the owner which one."),
        WindowResolution.Restricted => ToolResult.Error("That is a protected or system surface (a shell, terminal, security or administration tool). JARVIS doesn't control those."),
        WindowResolution.NotFound notFound => ToolResult.Error(notFound.Message),
        _ => ToolResult.Error("I couldn't find that window."),
    };

    private static ToolResult? CloseRefusal(DesktopControl desktop, ToolArguments args)
    {
        var resolution = desktop.Resolve(args.GetString("target"));
        var scope = args.GetString("scope");
        if (!string.IsNullOrEmpty(scope) && scope != "all")
        {
            return ToolResult.Error("The only supported scope is 'all'.");
        }

        if (scope == "all")
        {
            var application = resolution switch
            {
                WindowResolution.AmbiguousWindows many => many.Windows[0].Application,
                WindowResolution.Unique one => one.Window.Application,
                _ => null,
            };
            if (application is null)
            {
                return WindowRefusal(resolution);
            }

            var actual = desktop.WindowsOfApplication(application).Count;
            if (actual < 2)
            {
                return ToolResult.Error($"{application} has only one window; close it normally instead of using scope 'all'.");
            }

            return args.GetInt("count") == actual
                ? null
                : ToolResult.Error($"{application} has {actual} windows right now. To close all of them, pass scope 'all' with count {actual}, and only if the owner explicitly asked for all.");
        }

        if (resolution is WindowResolution.AmbiguousWindows several)
        {
            return ToolResult.Error(
                $"There are {several.Windows.Count} matching windows: {string.Join("; ", several.Windows.Take(5).Select(w => $"'{w.Title}' (id {w.Id})"))}. Nothing was closed. Ask the owner which one and pass its window id as the target. Only if the owner explicitly asked to close all {several.Windows.Count}, pass scope 'all' with count {several.Windows.Count}.");
        }

        return WindowRefusal(resolution);
    }

    private static ElementLookup Lookup(string toolName, ToolArguments args, DesktopControl desktop) =>
        desktop.FindElement(
            args.GetString("element"), args.GetString("target"), args.GetString("name"), null,
            toolName switch
            {
                WindowsTools.SetUiText => ElementPurpose.Text,
                WindowsTools.ScrollUi => args.GetString("direction") == "into_view" ? ElementPurpose.ScrollIntoView : ElementPurpose.Scroll,
                WindowsTools.SetUiRange => ElementPurpose.Range,
                _ => ElementPurpose.Operate,
            },
            args.GetString("direction"));

    private static ToolResult? ElementRefusal(string toolName, ToolArguments args, IApplicationCatalog catalog, DesktopControl desktop, ActionClassifier classifier)
    {
        if (toolName == WindowsTools.ScrollUi
            && (args.GetString("direction") is not ("up" or "down" or "left" or "right" or "into_view") || args.GetString("amount") is not (null or "small" or "large")))
        {
            return ToolResult.Error("direction must be up, down, left, right or into_view; amount must be small or large.");
        }

        if (toolName == WindowsTools.SetUiRange && args.GetInt("percent") is not (>= 0 and <= 100))
        {
            return ToolResult.Error("percent must be a whole number from 0 to 100.");
        }

        switch (Lookup(toolName, args, desktop))
        {
            case ElementLookup.NotFound notFound:
                return ToolResult.Error(notFound.Message);
            case ElementLookup.WindowProblem problem:
                return WindowRefusal(problem.Resolution);
            case ElementLookup.Ambiguous ambiguous:
                return ToolResult.Error(
                    $"There are {ambiguous.Candidates.Count} matching controls in {ambiguous.Window.Application}: {string.Join("; ", ambiguous.Candidates.Select(c => $"'{c.Name}' {c.ControlType}{(c.Context.Length > 0 ? " in " + c.Context : string.Empty)} (id {c.Id})"))}. Nothing was done. Ask the owner which one, then pass its element id.");
        }

        if (LocalCapabilityInvocation.FromTool(toolName, args, catalog, desktop) is not { } invocation)
        {
            return ToolResult.Error("That control can't be used that way.");
        }

        var verdict = classifier.Classify(invocation);
        return verdict.Class == ActionClass.Deny ? ToolResult.Error(verdict.Reason) : null;
    }

    private static ToolSafety SafetyOf(string toolName, ToolArguments args, IApplicationCatalog catalog, DesktopControl desktop, ActionClassifier classifier) =>
        LocalCapabilityInvocation.FromTool(toolName, args, catalog, desktop) is { } invocation && classifier.Classify(invocation).Class == ActionClass.LowRisk
            ? ToolSafety.LowRiskAction
            : ToolSafety.ReversibleAction;

    private static ToolResult Inspect(DesktopControl desktop, string? target, string? query, string? type)
    {
        var resolution = desktop.Resolve(target);
        if (resolution is not WindowResolution.Unique unique)
        {
            return WindowRefusal(resolution)!;
        }

        var wanted = ApplicationCatalog.Normalize(query ?? string.Empty);
        var all = desktop.Elements(unique.Window);
        var elements = all
            .Where(e => !e.Offscreen && (e.Name.Length > 0 || e.AutomationId.Length > 0))
            .Where(e => string.IsNullOrEmpty(type) || DesktopControl.ControlTypeMatches(e.ControlType, type))
            .ToList();

        List<UiElementInfo> chosen;
        var exact = 0;
        if (wanted.Length > 0)
        {
            var named = elements.Select(e => (Element: e, Name: ApplicationCatalog.Normalize(e.Name))).ToList();
            var exactMatches = named.Where(x => x.Name == wanted).Select(x => x.Element).ToList();
            exact = exactMatches.Count;
            chosen = [.. exactMatches, .. named.Where(x => x.Name != wanted && x.Name.Contains(wanted, StringComparison.Ordinal)).Select(x => x.Element)];
        }
        else
        {
            // Without a query the most useful controls come first: the ones a person can operate or type into.
            chosen = [.. elements
                .Where(e => e.Name.Length > 0)
                .OrderByDescending(e => e.PrimaryOperation is not null || e.Patterns.HasFlag(UiPatterns.Value))
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
        }

        var shown = chosen.Take(DesktopControl.MaxElementsListed).ToList();
        return ToolResult.Ok(new
        {
            window = new { id = unique.Window.Id, application = unique.Window.Application },
            matches = chosen.Count,
            elements = shown.Select(e => new
            {
                id = e.Id,
                name = e.Name.Length > 0 ? e.Name : null,
                type = e.ControlType,
                enabled = e.Enabled ? (bool?)null : false,
                actions = Actions(e),
                context = e.Context.Length > 0 ? e.Context : null,
                range = e.Range is { } r ? new { min = r.Minimum, max = r.Maximum, value = r.Current, percent = r.Percent } : null,
            }).ToArray(),
            scrollable = all.Any(e => e.Patterns.HasFlag(UiPatterns.ScrollVertical)) ? true : (bool?)null,
            note = shown.Count == 0
                ? all.Count == 0
                    ? "This application exposes few or no accessible controls; I may only be able to manage its window."
                    : "No accessible control matches that name."
                : exact > 1 ? "Several controls have exactly that name: do not guess, ask the owner which one."
                : chosen.Count > shown.Count ? "More controls exist: narrow it with a query." : null,
        });
    }

    private static string[] Actions(UiElementInfo e)
    {
        var list = new List<string>();
        if (e.Patterns.HasFlag(UiPatterns.Invoke))
        {
            list.Add("click");
        }

        if (e.Patterns.HasFlag(UiPatterns.Toggle))
        {
            list.Add("toggle");
        }

        if (e.Patterns.HasFlag(UiPatterns.SelectionItem))
        {
            list.Add("select");
        }

        if (e.Patterns.HasFlag(UiPatterns.ExpandCollapse))
        {
            list.Add("expand");
        }

        if (e.Patterns.HasFlag(UiPatterns.Value) && !e.IsReadOnly && !e.IsPassword)
        {
            list.Add("type");
        }

        if (e.Range is { ReadOnly: false })
        {
            list.Add("slide");
        }

        return [.. list];
    }

    private static object Describe(WindowInfo w) => new
    {
        id = w.Id,
        application = w.Application,
        title = w.Title,
        state = w.State.ToString().ToLowerInvariant(),
        active = w.Active,
    };

    private static string ApplicationOf(DesktopControl desktop, string? target) =>
        desktop.Resolve(target) is WindowResolution.Unique unique ? unique.Window.Application : target ?? "the window";

    private static string DescribeClose(DesktopControl desktop, ToolArguments args)
    {
        var resolution = desktop.Resolve(args.GetString("target"));
        if (args.GetString("scope") == "all")
        {
            var application = resolution switch
            {
                WindowResolution.AmbiguousWindows many => many.Windows[0].Application,
                WindowResolution.Unique one => one.Window.Application,
                _ => args.GetString("target") ?? "the application",
            };
            return $"Close all {args.GetInt("count")} windows of {application}";
        }

        return resolution is WindowResolution.Unique unique
            ? desktop.WindowsOfApplication(unique.Window.Application).Count > 1
                ? $"Close the {unique.Window.Application} window \"{unique.Window.Title}\""
                : $"Close {unique.Window.Application}"
            : $"Close {args.GetString("target")}";
    }

    private static string DescribeElement(DesktopControl desktop, string toolName, ToolArguments args, string verb, string? text = null)
    {
        if (Lookup(toolName, args, desktop) is not ElementLookup.Found found)
        {
            return $"{verb} a control";
        }

        var label = found.Element.Name.Length > 0 ? found.Element.Name : found.Element.ControlType;
        return toolName switch
        {
            WindowsTools.ScrollUi => $"Scroll {args.GetString("direction")?.Replace('_', ' ')} in {found.Window.Application}",
            WindowsTools.SetUiRange => $"Set \"{label}\" in {found.Window.Application} to {text}%",
            WindowsTools.SetUiText => $"Type \"{text}\" into the \"{label}\" field in {found.Window.Application}",
            _ => $"{verb} \"{label}\" in {found.Window.Application}",
        };
    }
}
