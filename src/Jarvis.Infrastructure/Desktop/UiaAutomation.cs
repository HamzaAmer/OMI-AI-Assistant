using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Jarvis.Infrastructure.Desktop;

/// <summary>
/// Microsoft UI Automation access to one validated window. It walks the control view breadth-first within a node and time budget
/// (never the whole tree), reports accessible facts, and performs exactly one pattern operation (Invoke, Toggle, SelectionItem,
/// ExpandCollapse, Value) on an element it has just re-checked against the expected name, type and automation id. It never clicks at
/// coordinates and never injects keyboard input. A window that exposes little or nothing is reported honestly as such.
/// </summary>
public sealed class UiaAutomation : IUiAutomation
{
    private const int MaxDepth = 14;
    private const int MaxNameLength = 100;
    private static readonly TimeSpan WalkBudget = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ActionBudget = TimeSpan.FromSeconds(3);

    private static readonly HashSet<string> InteractiveTypes = new(StringComparer.Ordinal)
    {
        "Button", "SplitButton", "MenuItem", "TabItem", "ListItem", "TreeItem", "Hyperlink", "CheckBox", "RadioButton", "Edit", "Document",
        "ComboBox", "DataItem", "Slider", "Spinner", "Tab", "List", "Tree",
    };

    private static readonly HashSet<string> ContextTypes = new(StringComparer.Ordinal)
    {
        "Window", "Pane", "Group", "ToolBar", "Tab", "List", "Tree", "Menu", "MenuBar", "Document",
    };

    public IReadOnlyList<RawUiElement> Describe(long handle, int maxNodes)
    {
        var result = new List<RawUiElement>();
        try
        {
            // One cross-process call per node returns everything needed (name, type, state, which patterns exist), instead of one call
            // per property: reading a large window is many times faster this way.
            var cache = BuildCache();
            AutomationElement root;
            using (cache.Activate())
            {
                root = AutomationElement.FromHandle(new IntPtr(handle));
            }

            var walker = TreeWalker.ControlViewWalker;
            var clock = Stopwatch.StartNew();
            var queue = new Queue<(AutomationElement Element, string Key, string Context, int Depth)>();
            queue.Enqueue((root, string.Empty, string.Empty, 0));
            var visited = 0;
            while (queue.Count > 0 && visited < maxNodes && clock.Elapsed < WalkBudget)
            {
                var (element, key, context, depth) = queue.Dequeue();
                visited++;
                var raw = ReadCached(element, key, context);
                if (raw is not null && depth > 0)
                {
                    result.Add(raw);
                }

                if (depth >= MaxDepth)
                {
                    continue;
                }

                var childContext = raw is { Name.Length: > 0 } named && ContextTypes.Contains(named.ControlType) ? Append(context, named.Name) : context;
                var index = 0;
                for (var child = FirstChild(walker, element, cache); child is not null && queue.Count < maxNodes; child = NextSibling(walker, child, cache))
                {
                    queue.Enqueue((child, key.Length == 0 ? index.ToString() : $"{key}/{index}", childContext, depth + 1));
                    index++;
                }
            }
        }
        catch (Exception failure) when (IsAutomationFailure(failure))
        {
            // The window went away or exposes nothing: report what was read so far.
        }

        return result;
    }

    private static CacheRequest BuildCache()
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        foreach (var property in new[]
                 {
                     AutomationElement.NameProperty, AutomationElement.ControlTypeProperty, AutomationElement.AutomationIdProperty,
                     AutomationElement.IsEnabledProperty, AutomationElement.IsOffscreenProperty, AutomationElement.IsPasswordProperty,
                     AutomationElement.IsInvokePatternAvailableProperty, AutomationElement.IsTogglePatternAvailableProperty,
                     AutomationElement.IsSelectionItemPatternAvailableProperty, AutomationElement.IsExpandCollapsePatternAvailableProperty,
                     AutomationElement.IsValuePatternAvailableProperty, AutomationElement.IsScrollPatternAvailableProperty,
                     AutomationElement.IsScrollItemPatternAvailableProperty, AutomationElement.IsRangeValuePatternAvailableProperty,
                 })
        {
            cache.Add(property);
        }

        cache.Add(ValuePattern.Pattern);
        cache.Add(ValuePattern.IsReadOnlyProperty);
        // A cached pattern only answers for the properties that were cached with it.
        cache.Add(ScrollPattern.Pattern);
        cache.Add(ScrollPattern.VerticallyScrollableProperty);
        cache.Add(ScrollPattern.HorizontallyScrollableProperty);
        cache.Add(RangeValuePattern.Pattern);
        cache.Add(RangeValuePattern.MinimumProperty);
        cache.Add(RangeValuePattern.MaximumProperty);
        cache.Add(RangeValuePattern.ValueProperty);
        cache.Add(RangeValuePattern.IsReadOnlyProperty);
        return cache;
    }

    private static RawUiElement? ReadCached(AutomationElement element, string key, string context)
    {
        try
        {
            var current = element.Cached;
            var name = current.Name ?? string.Empty;
            if (name.Length > MaxNameLength)
            {
                name = name[..MaxNameLength];
            }

            var controlType = ControlTypeName(current.ControlType);
            var patterns = UiPatterns.None;
            var readOnly = false;
            if (InteractiveTypes.Contains(controlType))
            {
                patterns |= Has(element, AutomationElement.IsInvokePatternAvailableProperty) ? UiPatterns.Invoke : UiPatterns.None;
                patterns |= Has(element, AutomationElement.IsTogglePatternAvailableProperty) ? UiPatterns.Toggle : UiPatterns.None;
                patterns |= Has(element, AutomationElement.IsSelectionItemPatternAvailableProperty) ? UiPatterns.SelectionItem : UiPatterns.None;
                patterns |= Has(element, AutomationElement.IsExpandCollapsePatternAvailableProperty) ? UiPatterns.ExpandCollapse : UiPatterns.None;
                if (Has(element, AutomationElement.IsValuePatternAvailableProperty))
                {
                    patterns |= UiPatterns.Value;
                    readOnly = element.TryGetCachedPattern(ValuePattern.Pattern, out var value) && ((ValuePattern)value).Cached.IsReadOnly;
                }
            }

            // Scrolling and sliders live on containers and custom controls too, so these are read for every node (they come with the batch).
            RangeInfo? range = null;
            if (Has(element, AutomationElement.IsScrollPatternAvailableProperty))
            {
                patterns |= UiPatterns.Scroll;
                if (element.TryGetCachedPattern(ScrollPattern.Pattern, out var scroll))
                {
                    var view = ((ScrollPattern)scroll).Cached;
                    patterns |= (view.VerticallyScrollable ? UiPatterns.ScrollVertical : UiPatterns.None) | (view.HorizontallyScrollable ? UiPatterns.ScrollHorizontal : UiPatterns.None);
                }
            }

            patterns |= Has(element, AutomationElement.IsScrollItemPatternAvailableProperty) ? UiPatterns.ScrollItem : UiPatterns.None;
            if (Has(element, AutomationElement.IsRangeValuePatternAvailableProperty) && element.TryGetCachedPattern(RangeValuePattern.Pattern, out var rangePattern))
            {
                var value = ((RangeValuePattern)rangePattern).Cached;
                patterns |= UiPatterns.RangeValue;
                range = new RangeInfo(value.Minimum, value.Maximum, value.Value, value.IsReadOnly);
            }

            return new RawUiElement(
                key, name, controlType, current.AutomationId ?? string.Empty, current.IsEnabled, current.IsOffscreen, current.IsPassword, readOnly,
                patterns, context, range);
        }
        catch (Exception failure) when (IsAutomationFailure(failure))
        {
            return null;
        }
    }

    private static bool Has(AutomationElement element, AutomationProperty property) => element.GetCachedPropertyValue(property) is true;

    public UiOutcome Perform(long handle, RawUiElement expected, UiOperation operation, string? text)
    {
        try
        {
            var element = Locate(handle, expected.Key);
            if (element is null)
            {
                return UiOutcome.NotAvailable;
            }

            // Re-check identity immediately before acting: a layout change must never redirect the action to another control.
            var current = Read(element, expected.Key, expected.Context);
            if (current is null || current.Name != expected.Name || current.ControlType != expected.ControlType || current.AutomationId != expected.AutomationId
                || !current.Enabled)
            {
                return UiOutcome.NotAvailable;
            }

            return operation switch
            {
                UiOperation.Invoke => Run(() => ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke()),
                UiOperation.Toggle => Run(() => ((TogglePattern)element.GetCurrentPattern(TogglePattern.Pattern)).Toggle()),
                UiOperation.Select => Run(() => ((SelectionItemPattern)element.GetCurrentPattern(SelectionItemPattern.Pattern)).Select()),
                UiOperation.ExpandCollapse => ToggleExpansion(element),
                UiOperation.SetText => SetText(element, current, text),
                UiOperation.Scroll => ScrollView(element, text),
                UiOperation.ScrollIntoView => Run(() => ((ScrollItemPattern)element.GetCurrentPattern(ScrollItemPattern.Pattern)).ScrollIntoView()),
                UiOperation.SetRange => SetRange(element, text),
                _ => UiOutcome.NotAvailable,
            };
        }
        catch (Exception failure) when (IsAutomationFailure(failure))
        {
            return UiOutcome.NotAvailable;
        }
    }

    private static UiOutcome ToggleExpansion(AutomationElement element)
    {
        var pattern = (ExpandCollapsePattern)element.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        switch (pattern.Current.ExpandCollapseState)
        {
            case ExpandCollapseState.Collapsed:
                return Run(pattern.Expand);
            case ExpandCollapseState.Expanded:
                return Run(pattern.Collapse);
            default:
                return UiOutcome.NotAvailable;
        }
    }

    private static UiOutcome SetText(AutomationElement element, RawUiElement current, string? text)
    {
        if (text is null || current.IsPassword || current.IsReadOnly)
        {
            return UiOutcome.NotAvailable;
        }

        var pattern = (ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern);
        return pattern.Current.IsReadOnly ? UiOutcome.NotAvailable : Run(() => pattern.SetValue(text));
    }

    private static UiOutcome ScrollView(AutomationElement element, string? payload)
    {
        var parts = (payload ?? string.Empty).Split(':');
        if (parts.Length != 2 || parts[1] is not ("small" or "large"))
        {
            return UiOutcome.NotAvailable;
        }

        var pattern = (ScrollPattern)element.GetCurrentPattern(ScrollPattern.Pattern);
        var large = parts[1] == "large";
        var none = ScrollAmount.NoAmount;
        var decrement = large ? ScrollAmount.LargeDecrement : ScrollAmount.SmallDecrement;
        var increment = large ? ScrollAmount.LargeIncrement : ScrollAmount.SmallIncrement;
        var view = pattern.Current;
        return parts[0] switch
        {
            "up" when view.VerticallyScrollable => Run(() => pattern.Scroll(none, decrement)),
            "down" when view.VerticallyScrollable => Run(() => pattern.Scroll(none, increment)),
            "left" when view.HorizontallyScrollable => Run(() => pattern.Scroll(decrement, none)),
            "right" when view.HorizontallyScrollable => Run(() => pattern.Scroll(increment, none)),
            _ => UiOutcome.NotAvailable,
        };
    }

    /// <summary>The percentage becomes a value from the control's own live minimum and maximum, so it can never leave the range.</summary>
    private static UiOutcome SetRange(AutomationElement element, string? payload)
    {
        if (payload is null || !int.TryParse(payload, out var percent) || percent is < 0 or > 100)
        {
            return UiOutcome.NotAvailable;
        }

        var pattern = (RangeValuePattern)element.GetCurrentPattern(RangeValuePattern.Pattern);
        var live = pattern.Current;
        if (live.IsReadOnly || live.Maximum <= live.Minimum)
        {
            return UiOutcome.NotAvailable;
        }

        var target = live.Minimum + (live.Maximum - live.Minimum) * percent / 100.0;
        return Run(() => pattern.SetValue(target));
    }

    /// <summary>Some controls block the caller until a dialog they open is dismissed, so the action gets a time budget.</summary>
    private static UiOutcome Run(Action action)
    {
        var task = Task.Run(action);
        try
        {
            if (!task.Wait(ActionBudget))
            {
                // It started and the control is waiting on something (typically a dialog): the action was delivered.
                return UiOutcome.Done;
            }
        }
        catch (AggregateException failure) when (failure.InnerException is not null && IsAutomationFailure(failure.InnerException))
        {
            return UiOutcome.NotAvailable;
        }

        return UiOutcome.Done;
    }

    private static RawUiElement? Read(AutomationElement element, string key, string context)
    {
        try
        {
            var current = element.Current;
            var name = current.Name ?? string.Empty;
            if (name.Length > MaxNameLength)
            {
                name = name[..MaxNameLength];
            }

            var controlType = ControlTypeName(current.ControlType);
            var patterns = UiPatterns.None;

            // This is one element, right before acting on it, so every supported pattern is looked at.
            RangeInfo? range = null;
            foreach (var pattern in element.GetSupportedPatterns())
            {
                if (pattern.Id == ScrollPattern.Pattern.Id)
                {
                    var view = ((ScrollPattern)element.GetCurrentPattern(ScrollPattern.Pattern)).Current;
                    patterns |= UiPatterns.Scroll | (view.VerticallyScrollable ? UiPatterns.ScrollVertical : UiPatterns.None)
                        | (view.HorizontallyScrollable ? UiPatterns.ScrollHorizontal : UiPatterns.None);
                    continue;
                }

                if (pattern.Id == ScrollItemPattern.Pattern.Id)
                {
                    patterns |= UiPatterns.ScrollItem;
                    continue;
                }

                if (pattern.Id == RangeValuePattern.Pattern.Id)
                {
                    var value = ((RangeValuePattern)element.GetCurrentPattern(RangeValuePattern.Pattern)).Current;
                    patterns |= UiPatterns.RangeValue;
                    range = new RangeInfo(value.Minimum, value.Maximum, value.Value, value.IsReadOnly);
                    continue;
                }

                if (pattern.Id == InvokePattern.Pattern.Id)
                {
                    patterns |= UiPatterns.Invoke;
                }
                else if (pattern.Id == TogglePattern.Pattern.Id)
                {
                    patterns |= UiPatterns.Toggle;
                }
                else if (pattern.Id == SelectionItemPattern.Pattern.Id)
                {
                    patterns |= UiPatterns.SelectionItem;
                }
                else if (pattern.Id == ExpandCollapsePattern.Pattern.Id)
                {
                    patterns |= UiPatterns.ExpandCollapse;
                }
                else if (pattern.Id == ValuePattern.Pattern.Id)
                {
                    patterns |= UiPatterns.Value;
                }
            }

            var readOnly = false;
            if (patterns.HasFlag(UiPatterns.Value))
            {
                readOnly = ((ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern)).Current.IsReadOnly;
            }

            return new RawUiElement(
                key, name, controlType,
                current.AutomationId ?? string.Empty, current.IsEnabled, current.IsOffscreen, current.IsPassword, readOnly, patterns, context, range);
        }
        catch (Exception failure) when (IsAutomationFailure(failure))
        {
            return null;
        }
    }

    private static AutomationElement? Locate(long handle, string key)
    {
        var element = AutomationElement.FromHandle(new IntPtr(handle));
        if (key.Length == 0)
        {
            return element;
        }

        var walker = TreeWalker.ControlViewWalker;
        foreach (var part in key.Split('/'))
        {
            if (!int.TryParse(part, out var index))
            {
                return null;
            }

            var child = FirstChild(walker, element);
            for (var i = 0; i < index && child is not null; i++)
            {
                child = NextSibling(walker, child);
            }

            if (child is null)
            {
                return null;
            }

            element = child;
        }

        return element;
    }

    private static AutomationElement? FirstChild(TreeWalker walker, AutomationElement element, CacheRequest? cache = null)
    {
        try
        {
            return cache is null ? walker.GetFirstChild(element) : walker.GetFirstChild(element, cache);
        }
        catch (Exception failure) when (IsAutomationFailure(failure))
        {
            return null;
        }
    }

    private static AutomationElement? NextSibling(TreeWalker walker, AutomationElement element, CacheRequest? cache = null)
    {
        try
        {
            return cache is null ? walker.GetNextSibling(element) : walker.GetNextSibling(element, cache);
        }
        catch (Exception failure) when (IsAutomationFailure(failure))
        {
            return null;
        }
    }

    private static string Append(string context, string name)
    {
        var clipped = name.Length > 30 ? name[..30] : name;
        var combined = context.Length == 0 ? clipped : context + " > " + clipped;
        return combined.Length > 80 ? combined[^80..] : combined;
    }

    /// <summary>Some providers report no control type at all; they are plain custom controls.</summary>
    private static string ControlTypeName(ControlType? type) =>
        type?.ProgrammaticName.Replace("ControlType.", string.Empty, StringComparison.Ordinal) ?? "Custom";

    private static bool IsAutomationFailure(Exception failure) =>
        failure is ElementNotAvailableException or NullReferenceException or COMException or InvalidOperationException or InvalidCastException or ArgumentException
            or System.ComponentModel.Win32Exception or TimeoutException or NotSupportedException;
}
