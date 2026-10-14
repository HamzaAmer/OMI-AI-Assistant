using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.Telegram;

namespace Jarvis.Infrastructure.Tests;

internal static class Flow
{
    public static LlmResponse Call(string tool, string args) => new(null, [new ToolCall("c1", tool, args)], "t/model");

    public static LlmResponse Say(string text) => new(text, [], "t/model");

    public static string IdOf(DesktopRig rig, string name) =>
        rig.Desktop.Elements(rig.Desktop.Windows().First()).First(e => e.Name == name).Id;

    public static string Capabilities(Harness h) =>
        string.Join(",", h.AuditLines.Select(l => JsonDocument.Parse(l).RootElement).Where(a => a.GetProperty("record").GetString() == "intent").Select(a => a.GetProperty("capability").GetString()));

    public static string Last(BrainService brain) => brain.History.Last(m => m.Role == ChatRole.Tool).Content!;

    public static async Task<(BrainService Brain, AutoGate Gate)> Do(Harness h, bool approve, string tool, string args)
    {
        var gate = new AutoGate(approve);
        var brain = new BrainService(new ScriptLlm(Call(tool, args), Say("ok")), h.Registry, gate);
        await brain.RespondAsync("go");
        return (brain, gate);
    }

    public static (DesktopRig Rig, NativeWindow Window) App(params RawUiElement[] elements)
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify Premium", "Spotify");
        rig.Tree(window, elements);
        return (rig, window);
    }
}

public class ScrollTests
{
    private static (DesktopRig, NativeWindow) Spotify() => Flow.App(
        DesktopRig.Element("0", "Main view", "Pane", UiPatterns.Scroll | UiPatterns.ScrollVertical),
        DesktopRig.Element("1", "Tracks", "List", UiPatterns.Scroll | UiPatterns.ScrollVertical | UiPatterns.ScrollHorizontal),
        DesktopRig.Element("2", "Row 40", "ListItem", UiPatterns.SelectionItem | UiPatterns.ScrollItem),
        DesktopRig.Element("3", "Label", "Text", UiPatterns.None),
        DesktopRig.Element("4", "Terminal output", "Pane", UiPatterns.Scroll | UiPatterns.ScrollVertical, context: "Terminal"),
        DesktopRig.Element("5", "Play"));

    [Fact]
    public async Task Scrolling_the_main_view_needs_no_tap_and_uses_the_whole_protected_path()
    {
        var (rig, _) = Spotify();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (_, gate) = await Flow.Do(h, false, "scroll_ui", "{\"target\":\"Spotify\",\"direction\":\"down\"}");

        Assert.Equal(0, gate.Asked);
        Assert.Equal(["Scroll Tracks = down:large"], rig.Ui.Actions); // lists and documents rank before plain panes
        Assert.Equal("ScrollUi", Flow.Capabilities(h));
        Assert.Contains("(down:large)", string.Join("\n", h.AuditLines));
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal(["completed"], h.Scalars("SELECT state FROM executions"));
    }

    [Fact]
    public async Task A_named_view_small_steps_and_horizontal_scrolling_are_supported_where_the_view_allows_them()
    {
        var (rig, _) = Spotify();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        await Flow.Do(h, false, "scroll_ui", "{\"target\":\"Spotify\",\"name\":\"Tracks\",\"direction\":\"right\",\"amount\":\"small\"}");
        await Flow.Do(h, false, "scroll_ui", "{\"target\":\"Spotify\",\"name\":\"Tracks\",\"direction\":\"up\",\"amount\":\"small\"}");
        Assert.Equal(["Scroll Tracks = right:small", "Scroll Tracks = up:small"], rig.Ui.Actions);
    }

    [Fact]
    public async Task An_item_can_be_brought_into_view_when_it_supports_it_and_not_otherwise()
    {
        var (rig, _) = Spotify();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        await Flow.Do(h, false, "scroll_ui", "{\"target\":\"Spotify\",\"name\":\"Row 40\",\"direction\":\"into_view\"}");
        Assert.Equal(["ScrollIntoView Row 40"], rig.Ui.Actions);

        var (brain, _) = await Flow.Do(h, false, "scroll_ui", "{\"target\":\"Spotify\",\"name\":\"Label\",\"direction\":\"into_view\"}");
        Assert.Contains("error", Flow.Last(brain));
        Assert.Single(rig.Ui.Actions);
    }

    [Fact]
    public async Task A_view_that_cannot_scroll_that_way_is_reported_cleanly_and_nothing_is_audited()
    {
        var (rig, _) = Spotify();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, gate) = await Flow.Do(h, true, "scroll_ui", "{\"target\":\"Spotify\",\"name\":\"Main view\",\"direction\":\"left\"}");

        Assert.Contains("error", Flow.Last(brain));
        Assert.Equal(0, gate.Asked);
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task A_window_without_any_scrollable_view_is_not_available()
    {
        var (rig, _) = Flow.App(DesktopRig.Element("0", "Play"));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, true, "scroll_ui", "{\"target\":\"Spotify\",\"direction\":\"down\"}");
        Assert.Contains("scrollable view", Flow.Last(brain));
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task A_stale_element_id_and_a_restricted_window_are_refused()
    {
        var (rig, _) = Spotify();
        var shell = rig.Add("Windows PowerShell", "powershell");
        rig.Tree(shell, DesktopRig.Element("0", "Output", "Pane", UiPatterns.Scroll | UiPatterns.ScrollVertical));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);

        var (stale, _) = await Flow.Do(h, true, "scroll_ui", "{\"element\":\"el-00000000-00000000\",\"direction\":\"down\"}");
        Assert.Contains("error", Flow.Last(stale));
        var (restricted, _) = await Flow.Do(h, true, "scroll_ui", "{\"target\":\"powershell\",\"direction\":\"down\"}");
        Assert.Contains("error", Flow.Last(restricted));
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task A_view_that_changed_before_the_action_is_never_scrolled()
    {
        var (rig, window) = Spotify();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var id = Flow.IdOf(rig, "Tracks");
        rig.Ui.Trees[window.Handle] = [DesktopRig.Element("0", "Different", "Pane", UiPatterns.Scroll | UiPatterns.ScrollVertical)];
        var (brain, _) = await Flow.Do(h, true, "scroll_ui", $"{{\"element\":\"{id}\",\"direction\":\"down\"}}");
        Assert.Contains("error", Flow.Last(brain));
        Assert.Empty(rig.Ui.Actions);
    }

    [Fact]
    public async Task A_terminal_view_is_never_scrolled()
    {
        var (rig, _) = Spotify();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, gate) = await Flow.Do(h, true, "scroll_ui", "{\"target\":\"Spotify\",\"name\":\"Terminal output\",\"direction\":\"down\"}");
        Assert.Contains("error", Flow.Last(brain));
        Assert.Equal(0, gate.Asked);
        Assert.Empty(rig.Ui.Actions);
    }

    [Fact]
    public void There_is_no_coordinate_wheel_or_key_parameter_and_odd_values_are_rejected()
    {
        var (rig, _) = Spotify();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var tool = h.Registry.Tools.Single(t => t.Name == "scroll_ui");
        Assert.Equal(["amount", "direction", "element", "name", "target"], tool.Parameters.Select(p => p.Name).Order());
        Assert.False(h.Registry.Validate(new ToolCall("1", "scroll_ui", "{\"direction\":\"down\",\"x\":10}")) is ToolValidation.Valid);
        Assert.False(h.Registry.Validate(new ToolCall("1", "scroll_ui", "{\"direction\":\"down\",\"delta\":120}")) is ToolValidation.Valid);
    }

    [Fact]
    public async Task Invalid_direction_or_amount_is_refused_before_anything_happens()
    {
        var (rig, _) = Spotify();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (a, _) = await Flow.Do(h, true, "scroll_ui", "{\"target\":\"Spotify\",\"direction\":\"sideways\"}");
        var (b, _) = await Flow.Do(h, true, "scroll_ui", "{\"target\":\"Spotify\",\"direction\":\"down\",\"amount\":\"huge\"}");
        Assert.Contains("error", Flow.Last(a));
        Assert.Contains("error", Flow.Last(b));
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }
}

public class RangeTests
{
    private static (DesktopRig, NativeWindow) Mixer() => Flow.App(
        DesktopRig.Element("0", "Volume", "Slider", UiPatterns.RangeValue, range: new RangeInfo(0, 100, 50, false)),
        DesktopRig.Element("1", "Zoom", "Slider", UiPatterns.RangeValue, range: new RangeInfo(10, 500, 100, false)),
        DesktopRig.Element("2", "Order quantity", "Slider", UiPatterns.RangeValue, range: new RangeInfo(0, 1000, 10, false)),
        DesktopRig.Element("3", "Equalizer band", "Slider", UiPatterns.RangeValue, range: new RangeInfo(-12, 12, 0, false)),
        DesktopRig.Element("4", "Seek", "Slider", UiPatterns.RangeValue, range: new RangeInfo(0, 200, 30, true)),
        DesktopRig.Element("5", "Volume", "Slider", UiPatterns.RangeValue, range: new RangeInfo(0, 100, 20, false), context: "Terminal"));

    [Fact]
    public async Task The_range_is_readable_through_inspection()
    {
        var (rig, _) = Mixer();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, false, "find_ui_element", "{\"target\":\"Spotify\",\"query\":\"zoom\"}");
        using var json = JsonDocument.Parse(Flow.Last(brain));
        var range = json.RootElement.GetProperty("elements")[0].GetProperty("range");
        Assert.Equal(10, range.GetProperty("min").GetDouble());
        Assert.Equal(500, range.GetProperty("max").GetDouble());
        Assert.Equal(100, range.GetProperty("value").GetDouble());
        Assert.Equal(18, range.GetProperty("percent").GetInt32());
    }

    [Fact]
    public async Task A_harmless_volume_change_runs_without_a_tap_through_the_protected_path()
    {
        var (rig, _) = Mixer();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (_, gate) = await Flow.Do(h, false, "set_ui_range", $"{{\"element\":\"{Flow.IdOf(rig, "Zoom")}\",\"percent\":40}}");

        Assert.Equal(0, gate.Asked);
        Assert.Equal(["SetRange Zoom = 40"], rig.Ui.Actions);
        Assert.Equal("SetUiRange", Flow.Capabilities(h));
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal(["completed"], h.Scalars("SELECT state FROM executions"));
    }

    [Fact]
    public async Task Zoom_by_name_is_harmless_too()
    {
        var (rig, _) = Mixer();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (_, gate) = await Flow.Do(h, false, "set_ui_range", "{\"target\":\"Spotify\",\"name\":\"Zoom\",\"percent\":0}");
        Assert.Equal(0, gate.Asked);
        Assert.Equal(["SetRange Zoom = 0"], rig.Ui.Actions);
    }

    [Theory]
    [InlineData(101)]
    [InlineData(-1)]
    [InlineData(150)]
    public async Task A_value_outside_the_range_is_rejected_before_anything_happens(int percent)
    {
        var (rig, _) = Mixer();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var arguments = $"{{\"target\":\"Spotify\",\"name\":\"Zoom\",\"percent\":{percent}}}";
        Assert.False(h.Registry.Validate(new ToolCall("1", "set_ui_range", arguments)) is ToolValidation.Valid);
        var (brain, _) = await Flow.Do(h, true, "set_ui_range", arguments);
        Assert.Contains("error", Flow.Last(brain));
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task A_read_only_slider_and_a_stale_slider_are_refused()
    {
        var (rig, window) = Mixer();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (readOnly, _) = await Flow.Do(h, true, "set_ui_range", "{\"target\":\"Spotify\",\"name\":\"Seek\",\"percent\":10}");
        Assert.Contains("error", Flow.Last(readOnly));

        var id = Flow.IdOf(rig, "Zoom");
        rig.Ui.Trees[window.Handle] = [DesktopRig.Element("1", "Other", "Slider", UiPatterns.RangeValue, range: new RangeInfo(0, 1, 0, false))];
        var (stale, _) = await Flow.Do(h, true, "set_ui_range", $"{{\"element\":\"{id}\",\"percent\":10}}");
        Assert.Contains("error", Flow.Last(stale));
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task A_consequential_slider_is_refused_without_even_asking()
    {
        var (rig, _) = Mixer();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, gate) = await Flow.Do(h, true, "set_ui_range", "{\"target\":\"Spotify\",\"name\":\"Order quantity\",\"percent\":90}");
        Assert.Contains("error", Flow.Last(brain));
        Assert.Equal(0, gate.Asked);
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task An_unknown_slider_needs_approval_and_a_denial_has_zero_effect()
    {
        var (rig, _) = Mixer();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (_, denied) = await Flow.Do(h, false, "set_ui_range", "{\"target\":\"Spotify\",\"name\":\"Equalizer band\",\"percent\":75}");
        Assert.Equal(1, denied.Asked);
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);

        var (_, approved) = await Flow.Do(h, true, "set_ui_range", "{\"target\":\"Spotify\",\"name\":\"Equalizer band\",\"percent\":75}");
        Assert.Equal(1, approved.Asked);
        Assert.Equal(["SetRange Equalizer band = 75"], rig.Ui.Actions);
        Assert.Equal("SetUiRange", Flow.Capabilities(h));
    }

    [Fact]
    public async Task A_slider_inside_a_terminal_is_denied()
    {
        var (rig, _) = Mixer();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var terminal = rig.Desktop.Elements(rig.Desktop.Windows().First()).Last(e => e.Name == "Volume").Id;
        var (brain, gate) = await Flow.Do(h, true, "set_ui_range", $"{{\"element\":\"{terminal}\",\"percent\":10}}");
        Assert.Contains("error", Flow.Last(brain));
        Assert.Equal(0, gate.Asked);
        Assert.Empty(rig.Ui.Actions);
    }

    [Fact]
    public async Task A_restricted_window_has_no_reachable_sliders()
    {
        var (rig, _) = Mixer();
        var shell = rig.Add("Windows PowerShell", "powershell");
        rig.Tree(shell, DesktopRig.Element("0", "Volume", "Slider", UiPatterns.RangeValue, range: new RangeInfo(0, 100, 1, false)));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, true, "set_ui_range", "{\"target\":\"powershell\",\"name\":\"Volume\",\"percent\":10}");
        Assert.Contains("error", Flow.Last(brain));
        Assert.Empty(rig.Ui.Actions);
    }

    [Fact]
    public void The_range_math_stays_inside_the_range()
    {
        var range = new RangeInfo(10, 500, 100, false);
        Assert.Equal(10, range.AtPercent(0));
        Assert.Equal(500, range.AtPercent(100));
        Assert.Equal(500, range.AtPercent(999));
        Assert.Equal(10, range.AtPercent(-5));
    }
}

public class DialogTests
{
    [Fact]
    public async Task A_close_that_works_reports_no_dialog()
    {
        var rig = new DesktopRig();
        rig.Add("Untitled - Notepad", "notepad");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, true, "close_application", "{\"target\":\"Notepad\"}");
        Assert.Contains("success", Flow.Last(brain));
        Assert.DoesNotContain("waiting", Flow.Last(brain));
    }

    [Fact]
    public async Task A_save_dialog_window_is_named_by_its_own_wording_and_never_answered()
    {
        var rig = new DesktopRig();
        rig.Windows.CloseWorks = false;
        var notepad = rig.Add("Untitled - Notepad", "notepad");
        var dialog = rig.AddDialog(notepad, "Notepad");
        rig.Ui.Trees[dialog.Handle] =
        [
            DesktopRig.Element("t", "Do you want to save changes to Untitled?", "Text", UiPatterns.None),
            DesktopRig.Element("s", "Save"), DesktopRig.Element("n", "Don't save"), DesktopRig.Element("c", "Cancel"),
        ];
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, gate) = await Flow.Do(h, true, "close_application", "{\"target\":\"Notepad\"}");

        var result = Flow.Last(brain);
        Assert.Contains("did not close", result);
        Assert.Contains("Do you want to save changes to Untitled?", result);
        Assert.Contains("no answer was chosen", result);
        Assert.DoesNotContain("win-", result);
        Assert.DoesNotContain(notepad.Handle.ToString(), result);
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(rig.Processes.Terminated);
        Assert.Equal(1, gate.Asked);
    }

    [Fact]
    public async Task A_confirmation_shown_inside_the_window_is_surfaced_too()
    {
        var rig = new DesktopRig();
        rig.Windows.CloseWorks = false;
        var code = rig.Add("main.cs - Visual Studio Code", "Code");
        rig.Tree(code, DesktopRig.Element("0", "Do you want to save the changes you made to main.cs?", "Text", UiPatterns.None, context: "Dialog"), DesktopRig.Element("1", "Save"));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, true, "close_application", "{\"target\":\"Visual Studio Code\"}");
        Assert.Contains("waiting on", Flow.Last(brain));
        Assert.Contains("save the changes", Flow.Last(brain));
        Assert.Empty(rig.Ui.Actions);
    }

    [Fact]
    public async Task Without_a_readable_dialog_the_message_is_generic()
    {
        var rig = new DesktopRig();
        rig.Windows.CloseWorks = false;
        rig.Add("Untitled - Notepad", "notepad");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, true, "close_application", "{\"target\":\"Notepad\"}");
        Assert.Contains("did not close", Flow.Last(brain));
        Assert.Contains("blocking dialog", Flow.Last(brain));
        Assert.DoesNotContain("waiting on", Flow.Last(brain));
    }

    [Fact]
    public async Task Answering_the_dialog_is_a_separate_action_that_needs_its_own_approval()
    {
        var rig = new DesktopRig();
        rig.Windows.CloseWorks = false;
        var notepad = rig.Add("Untitled - Notepad", "notepad");
        rig.Tree(notepad, DesktopRig.Element("0", "Do you want to save changes?", "Text", UiPatterns.None, context: "Dialog"), DesktopRig.Element("1", "Don't save"));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        await Flow.Do(h, true, "close_application", "{\"target\":\"Notepad\"}");
        Assert.Empty(rig.Ui.Actions);

        var (_, gate) = await Flow.Do(h, false, "invoke_ui_element", "{\"target\":\"Notepad\",\"name\":\"Don't save\"}");
        Assert.Equal(1, gate.Asked);
        Assert.Empty(rig.Ui.Actions);
    }

    [Fact]
    public void Telegram_says_what_the_application_is_waiting_on_and_nothing_internal()
    {
        var text = TelegramTransport.OutcomeText(
            "close_application", "{\"target\":\"notepad\"}",
            new ToolResult(false, "{\"error\":\"Notepad did not close: it is waiting on \\\"Save changes?\\\". Nothing was forced and no answer was chosen; ask the owner what to do.\"}"));
        Assert.Equal("⚠️ Approved, but Notepad did not close: it is waiting on \"Save changes?\". Nothing was forced.", text);
        Assert.DoesNotContain("el-", text);
        Assert.Equal("✅ Approved — scrolled.", TelegramTransport.OutcomeText("scroll_ui", "{}", new ToolResult(true, "{}")));
        Assert.Equal("✅ Approved — adjusted.", TelegramTransport.OutcomeText("set_ui_range", "{}", new ToolResult(true, "{}")));
    }
}

public class TreeKindTests
{
    [Theory]
    [InlineData("Notepad")]
    [InlineData("HwndWrapper[App.exe;;3f2a]")]
    [InlineData("Chrome_WidgetWin_1")]
    [InlineData("ApplicationFrameWindow")]
    public async Task Win32_Wpf_Electron_and_Store_windows_are_inspected_the_same_way(string windowClass)
    {
        var rig = new DesktopRig();
        var window = rig.Add("Some App", "mystery", windowClass);
        rig.Tree(window, DesktopRig.Element("0", "Settings"), DesktopRig.Element("1", "Search", "Edit", UiPatterns.Value));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, false, "inspect_window_ui", "{\"target\":\"mystery\"}");
        using var json = JsonDocument.Parse(Flow.Last(brain));
        Assert.Equal(2, json.RootElement.GetProperty("matches").GetInt32());
    }

    [Fact]
    public async Task A_chromium_like_window_is_read_again_after_the_accessibility_warm_up()
    {
        var rig = new DesktopRig(warmUp: TimeSpan.FromMilliseconds(1));
        var window = rig.Add("Spotify", "Spotify");
        rig.Tree(window, DesktopRig.Element("0", "Home", "TabItem", UiPatterns.SelectionItem), DesktopRig.Element("1", "Library", "TabItem", UiPatterns.SelectionItem));
        rig.Ui.SparseReads[window.Handle] = 1;
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, false, "inspect_window_ui", "{\"target\":\"Spotify\"}");
        using var json = JsonDocument.Parse(Flow.Last(brain));
        Assert.Equal(2, json.RootElement.GetProperty("matches").GetInt32());
        Assert.Equal(2, rig.Ui.DescribeCalls);
    }

    [Fact]
    public async Task A_window_with_no_accessible_tree_is_window_only_and_still_manageable()
    {
        var rig = new DesktopRig();
        var qt = rig.Add("5.mkv - VLC media player", "vlc", "Qt5QWindowIcon");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, false, "inspect_window_ui", "{\"target\":\"vlc\"}");
        Assert.Contains("few or no accessible controls", Flow.Last(brain));

        var (_, gate) = await Flow.Do(h, false, "maximize_window", "{\"target\":\"vlc\"}");
        Assert.Equal(0, gate.Asked);
        Assert.Contains($"maximize {qt.Handle}", rig.Windows.Log);
    }

    [Fact]
    public async Task A_large_tree_is_summarized_and_never_dumped_into_the_model()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify", "Spotify");
        rig.Tree(window, [.. Enumerable.Range(0, 800).Select(i => DesktopRig.Element(i.ToString(), $"Track number {i:000}", "ListItem", UiPatterns.SelectionItem, context: "Your Library"))]);
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, _) = await Flow.Do(h, false, "inspect_window_ui", "{\"target\":\"Spotify\"}");
        var content = Flow.Last(brain);
        using var json = JsonDocument.Parse(content);
        Assert.Equal(DesktopControl.MaxElementsListed, json.RootElement.GetProperty("elements").GetArrayLength());
        Assert.True(content.Length < 4_000, $"inspection result was {content.Length} characters");
    }

    [Fact]
    public async Task Duplicate_buttons_are_a_shortlist_with_their_context()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Some App", "mystery");
        rig.Tree(window, DesktopRig.Element("0", "Play", context: "Header"), DesktopRig.Element("1", "Play", context: "Footer"));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, gate) = await Flow.Do(h, true, "invoke_ui_element", "{\"target\":\"mystery\",\"name\":\"Play\"}");
        var result = Flow.Last(brain);
        Assert.Contains("Header", result);
        Assert.Contains("Footer", result);
        Assert.Equal(0, gate.Asked);
        Assert.Empty(rig.Ui.Actions);
    }

    [Fact]
    public async Task A_window_that_disappears_between_steps_changes_nothing()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify", "Spotify");
        rig.Tree(window, DesktopRig.Element("0", "Play"));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var id = Flow.IdOf(rig, "Play");
        rig.Windows.Windows.Clear();
        var (brain, _) = await Flow.Do(h, true, "invoke_ui_element", $"{{\"element\":\"{id}\"}}");
        Assert.Contains("error", Flow.Last(brain));
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }
}

public class BoundedReadTests
{
    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Repeated_reads_of_a_slow_window_never_pile_up_abandoned_work()
    {
        var rig = new DesktopRig(readLimit: TimeSpan.FromMilliseconds(100), coolDown: TimeSpan.FromMinutes(5));
        var vlc = rig.Add("5.mkv - VLC", "vlc", "Qt5QWindowIcon");
        rig.Ui.Trees[vlc.Handle] = [DesktopRig.Element("0", "Play")];
        rig.Ui.Slow.Add(vlc.Handle);
        try
        {
            var window = rig.Desktop.Windows().Single();
            Assert.Empty(rig.Desktop.Elements(window));
            Assert.Equal(1, rig.Desktop.StuckReads);

            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 50; i++)
            {
                Assert.Empty(rig.Desktop.Elements(window));
            }

            Assert.True(clock.ElapsedMilliseconds < 1_000, "later reads must fail fast");
            Assert.Equal(1, rig.Ui.DescribeCalls);
            Assert.Equal(1, rig.Ui.MaxInFlight);
        }
        finally
        {
            rig.Ui.Release.Set();
        }

        await WaitUntil(() => rig.Desktop.StuckReads == 0);
        Assert.Equal(0, rig.Desktop.StuckReads);
    }

    [Fact]
    public async Task The_total_number_of_abandoned_reads_is_capped()
    {
        var rig = new DesktopRig(readLimit: TimeSpan.FromMilliseconds(80), coolDown: TimeSpan.FromMinutes(5), maxStuckReads: 2);
        for (var i = 0; i < 5; i++)
        {
            var window = rig.Add($"Slow {i}", $"slow{i}", "Qt5QWindowIcon");
            rig.Ui.Trees[window.Handle] = [DesktopRig.Element("0", "Play")];
            rig.Ui.Slow.Add(window.Handle);
        }

        try
        {
            foreach (var window in rig.Desktop.Windows())
            {
                Assert.Empty(rig.Desktop.Elements(window));
            }

            Assert.Equal(2, rig.Ui.DescribeCalls);
            Assert.Equal(2, rig.Desktop.StuckReads);
            Assert.True(rig.Ui.MaxInFlight <= 2);
        }
        finally
        {
            rig.Ui.Release.Set();
        }

        await WaitUntil(() => rig.Desktop.StuckReads == 0);
    }

    [Fact]
    public async Task A_window_is_read_again_once_its_abandoned_read_has_finished_and_the_cool_down_has_passed()
    {
        var rig = new DesktopRig(readLimit: TimeSpan.FromMilliseconds(80), coolDown: TimeSpan.FromMilliseconds(100));
        var window = rig.Add("Late", "late");
        rig.Ui.Trees[window.Handle] = [DesktopRig.Element("0", "Play")];
        rig.Ui.Slow.Add(window.Handle);
        var info = rig.Desktop.Windows().Single();
        Assert.Empty(rig.Desktop.Elements(info));

        rig.Ui.Slow.Remove(window.Handle);
        rig.Ui.Release.Set();
        await WaitUntil(() => rig.Desktop.StuckReads == 0);
        await Task.Delay(150);
        Assert.Single(rig.Desktop.Elements(info));
    }

    [Fact]
    public async Task A_slow_window_does_not_stop_the_tools_from_answering_and_window_actions_still_work()
    {
        var rig = new DesktopRig(readLimit: TimeSpan.FromMilliseconds(80), coolDown: TimeSpan.FromMinutes(5));
        var vlc = rig.Add("5.mkv - VLC", "vlc", "Qt5QWindowIcon");
        rig.Ui.Trees[vlc.Handle] = [DesktopRig.Element("0", "Play")];
        rig.Ui.Slow.Add(vlc.Handle);
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        try
        {
            for (var i = 0; i < 5; i++)
            {
                var (brain, _) = await Flow.Do(h, false, "inspect_window_ui", "{\"target\":\"vlc\"}");
                Assert.Contains("few or no accessible controls", Flow.Last(brain));
            }

            var (_, gate) = await Flow.Do(h, false, "minimize_window", "{\"target\":\"vlc\"}");
            Assert.Equal(0, gate.Asked);
            Assert.Contains($"minimize {vlc.Handle}", rig.Windows.Log);
            Assert.Equal(1, rig.Ui.DescribeCalls);
        }
        finally
        {
            rig.Ui.Release.Set();
        }
    }
}

public class MediaAndTextFlowTests
{
    private static (DesktopRig, NativeWindow) Player() => Flow.App(
        DesktopRig.Element("0", "Play"), DesktopRig.Element("1", "Pause"), DesktopRig.Element("2", "Next"), DesktopRig.Element("3", "Previous"),
        DesktopRig.Element("4", "Mute"), DesktopRig.Element("5", "Shuffle"), DesktopRig.Element("6", "Repeat"),
        DesktopRig.Element("7", "Buy Premium"), DesktopRig.Element("8", "Add to Playlist"), DesktopRig.Element("9", "Like"), DesktopRig.Element("10", "Follow"),
        DesktopRig.Element("11", "Delete playlist"), DesktopRig.Element("12", "Search", "Edit", UiPatterns.Value, automationId: "search"),
        DesktopRig.Element("13", "Message", "Edit", UiPatterns.Value, context: "Chat"));

    [Theory]
    [InlineData("Play")]
    [InlineData("Pause")]
    [InlineData("Next")]
    [InlineData("Previous")]
    [InlineData("Mute")]
    [InlineData("Shuffle")]
    [InlineData("Repeat")]
    public async Task Media_controls_run_directly_through_the_protected_path(string control)
    {
        var (rig, _) = Player();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (_, gate) = await Flow.Do(h, false, "invoke_ui_element", $"{{\"target\":\"Spotify\",\"name\":\"{control}\"}}");
        Assert.Equal(0, gate.Asked);
        Assert.Equal([$"Invoke {control}"], rig.Ui.Actions);
        Assert.Equal("InvokeUiElement", Flow.Capabilities(h));
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
    }

    [Theory]
    [InlineData("Buy Premium")]
    [InlineData("Add to Playlist")]
    [InlineData("Like")]
    [InlineData("Follow")]
    [InlineData("Delete playlist")]
    public async Task Account_playlist_or_unknown_controls_never_run_without_approval(string control)
    {
        var (rig, _) = Player();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (_, gate) = await Flow.Do(h, false, "invoke_ui_element", $"{{\"target\":\"Spotify\",\"name\":\"{control}\"}}");
        Assert.Equal(1, gate.Asked);
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task Typing_into_search_never_presses_enter_or_any_other_control()
    {
        var (rig, _) = Player();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (_, gate) = await Flow.Do(h, false, "set_ui_text", "{\"target\":\"Spotify\",\"name\":\"Search\",\"text\":\"Metallica\"}");
        Assert.Equal(0, gate.Asked);
        Assert.Equal(["SetText Search = Metallica"], rig.Ui.Actions);
        Assert.Equal("SetUiText", Flow.Capabilities(h));
    }

    [Fact]
    public async Task A_message_composer_needs_approval_and_sending_is_a_separate_action()
    {
        var (rig, _) = Player();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (_, denied) = await Flow.Do(h, false, "set_ui_text", "{\"target\":\"Spotify\",\"name\":\"Message\",\"text\":\"hello\"}");
        Assert.Equal(1, denied.Asked);
        Assert.Empty(rig.Ui.Actions);

        var (_, approved) = await Flow.Do(h, true, "set_ui_text", "{\"target\":\"Spotify\",\"name\":\"Message\",\"text\":\"hello\"}");
        Assert.Equal(1, approved.Asked);
        Assert.Equal(["SetText Message = hello"], rig.Ui.Actions);
    }
}

public class ConversationFlowTests
{
    [Fact]
    public async Task Open_maximize_inspect_find_invoke_and_minimize_follow_the_window_in_context()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify Premium", "Spotify");
        rig.Tree(window, DesktopRig.Element("0", "Home", "TabItem", UiPatterns.SelectionItem), DesktopRig.Element("1", "Library", "TabItem", UiPatterns.SelectionItem));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new AutoGate(false);
        var brain = new BrainService(
            new ScriptLlm(
                Flow.Call("open_application", "{\"name\":\"Spotify\"}"), Flow.Say("opened"),
                Flow.Call("maximize_window", "{\"target\":\"Spotify\"}"), Flow.Say("maximized"),
                Flow.Call("inspect_window_ui", "{}"), Flow.Say("looked"),
                Flow.Call("find_ui_element", "{\"query\":\"Library\"}"), Flow.Say("found"),
                Flow.Call("invoke_ui_element", "{\"name\":\"Library\"}"), Flow.Say("done"),
                Flow.Call("minimize_window", "{}"), Flow.Say("minimized")),
            h.Registry, gate);
        foreach (var turn in new[] { "افتح Spotify", "كبرها", "وريني اللي فيها", "دور على Library", "اضغط Library", "صغرها" })
        {
            await brain.RespondAsync(turn);
        }

        Assert.Equal(0, gate.Asked);
        Assert.Single(rig.Processes.Started);
        Assert.Equal(["maximize", "minimize"], rig.Windows.Log.Select(l => l.Split(' ')[0]));
        Assert.Equal(["Select Library"], rig.Ui.Actions);
        Assert.Equal("OpenInstalledApplication,MaximizeWindow,InvokeUiElement,MinimizeWindow", Flow.Capabilities(h));
        Assert.Equal(4, h.Scalars("SELECT json_extract(json, '$.state') FROM tasks").Count(s => s == "SUCCEEDED"));
    }

    [Fact]
    public async Task The_second_listed_element_can_be_chosen_by_position_through_its_id()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify Premium", "Spotify");
        rig.Tree(window, DesktopRig.Element("0", "Home", "TabItem", UiPatterns.SelectionItem), DesktopRig.Element("1", "Library", "TabItem", UiPatterns.SelectionItem));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (listing, _) = await Flow.Do(h, false, "inspect_window_ui", "{\"target\":\"Spotify\"}");
        using var json = JsonDocument.Parse(Flow.Last(listing));
        var second = json.RootElement.GetProperty("elements")[1];
        await Flow.Do(h, false, "invoke_ui_element", $"{{\"element\":\"{second.GetProperty("id").GetString()}\"}}");
        Assert.Single(rig.Ui.Actions);
        Assert.StartsWith("Select ", rig.Ui.Actions[0]);
    }

    [Fact]
    public async Task Context_expires_and_a_missing_target_then_fails_closed()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify Premium", "Spotify");
        rig.Tree(window, DesktopRig.Element("0", "Home", "TabItem", UiPatterns.SelectionItem));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        await Flow.Do(h, false, "focus_window", "{\"target\":\"Spotify\"}");

        var (fresh, _) = await Flow.Do(h, false, "maximize_window", "{}");
        Assert.Contains("success", Flow.Last(fresh));

        rig.Time.Advance(TimeSpan.FromMinutes(16));
        var (expired, _) = await Flow.Do(h, false, "maximize_window", "{}");
        Assert.Contains("error", Flow.Last(expired));
        Assert.Equal(2, rig.Windows.Log.Count);
    }

    [Fact]
    public async Task Two_windows_of_one_application_fail_closed_for_a_named_control()
    {
        var rig = new DesktopRig();
        var first = rig.Add("Chrome one", "chrome");
        var second = rig.Add("Chrome two", "chrome", pid: first.Pid);
        rig.Tree(first, DesktopRig.Element("0", "Home", "TabItem", UiPatterns.SelectionItem));
        rig.Tree(second, DesktopRig.Element("0", "Home", "TabItem", UiPatterns.SelectionItem));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var (brain, gate) = await Flow.Do(h, true, "invoke_ui_element", "{\"target\":\"Chrome\",\"name\":\"Home\"}");
        Assert.Contains("matching windows", Flow.Last(brain));
        Assert.Equal(0, gate.Asked);
        Assert.Empty(rig.Ui.Actions);
    }
}

public class TokenBudgetTests
{
    [Fact]
    public void The_prompt_and_tool_descriptions_stay_compact()
    {
        var rig = new DesktopRig();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var tools = h.Registry.Tools.Sum(t => t.Name.Length + t.Description.Length + t.Parameters.Sum(p => p.Name.Length + p.Description.Length));
        var prompt = BrainService.SystemPrompt.Length;
        var report = Environment.GetEnvironmentVariable("PROBE_OUT");
        if (!string.IsNullOrEmpty(report))
        {
            File.WriteAllText(report, $"prompt={prompt} chars, tools={h.Registry.Tools.Count} definitions={tools} chars");
        }

        Assert.True(prompt < 3_000, $"system prompt is {prompt} characters");
        // Control Expansion v1 added 19 tools (about 2.6 k characters, kept as short as they can be): 13.5 k became 15.6 k.
        Assert.True(tools < 15_600, $"tool definitions are {tools} characters");
    }
}
