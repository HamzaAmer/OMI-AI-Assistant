using System.Text.Json;
using Jarvis.Application.Ports;
using Jarvis.Brain;
using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

public class UiRiskPolicyTests
{
    private static UiElementInfo El(string name, string type = "Button", UiPatterns patterns = UiPatterns.Invoke, string automationId = "", bool enabled = true,
        bool password = false, bool readOnly = false, string context = "") =>
        new("el-00000000-00000000", "win-00000000", name, type, automationId, enabled, false, password, readOnly, patterns, context, "0");

    [Theory]
    [InlineData("Play", "Button")]
    [InlineData("Pause", "Button")]
    [InlineData("Play/Pause", "Button")]
    [InlineData("Next", "Button")]
    [InlineData("Previous", "Button")]
    [InlineData("Shuffle", "ToggleButton")]
    [InlineData("Library", "ListItem")]
    [InlineData("Home", "Button")]
    [InlineData("Settings", "Button")]
    [InlineData("Search", "Button")]
    [InlineData("تشغيل", "Button")]
    [InlineData("للخلف", "Button")]
    [InlineData("للأمام", "Button")]
    [InlineData("ابحث", "Button")]
    [InlineData("تصفّح", "Button")]
    [InlineData("كتم الصوت", "Button")]
    [InlineData("الصفحة الرئيسية", "Button")]
    [InlineData("السابق", "Button")]
    public void Navigation_and_media_controls_are_low_risk(string name, string type)
    {
        // ToggleButton is not a pattern type name UI Automation reports for plain buttons; the actionable list covers Button/CheckBox etc.
        var type2 = type == "ToggleButton" ? "CheckBox" : type;
        Assert.Equal(ActionClass.LowRisk, UiRiskPolicy.ClassifyInvoke(El(name, type2), UiOperation.Invoke).Class);
    }

    [Fact]
    public void Switching_a_tab_and_expanding_or_collapsing_are_low_risk()
    {
        Assert.Equal(ActionClass.LowRisk, UiRiskPolicy.ClassifyInvoke(El("Anything", "TabItem", UiPatterns.SelectionItem), UiOperation.Select).Class);
        Assert.Equal(ActionClass.LowRisk, UiRiskPolicy.ClassifyInvoke(El("Your folders", "TreeItem", UiPatterns.ExpandCollapse), UiOperation.ExpandCollapse).Class);
    }

    [Theory]
    [InlineData("Send")]
    [InlineData("Send message")]
    [InlineData("Submit")]
    [InlineData("Post")]
    [InlineData("Publish")]
    [InlineData("Buy now")]
    [InlineData("Pay")]
    [InlineData("Checkout")]
    [InlineData("Delete")]
    [InlineData("Remove from library")]
    [InlineData("Uninstall")]
    [InlineData("Install update")]
    [InlineData("Save")]
    [InlineData("Save as")]
    [InlineData("OK")]
    [InlineData("Yes")]
    [InlineData("Accept")]
    [InlineData("I agree")]
    [InlineData("Sign in")]
    [InlineData("Log out")]
    [InlineData("Share")]
    [InlineData("Upload")]
    [InlineData("Download")]
    [InlineData("Account settings")]
    [InlineData("Privacy settings")]
    [InlineData("Place order")]
    [InlineData("حذف")]
    [InlineData("إرسال")]
    public void Anything_that_could_send_buy_save_delete_install_or_confirm_needs_approval(string name) =>
        Assert.Equal(ActionClass.ApprovalRequired, UiRiskPolicy.ClassifyInvoke(El(name), UiOperation.Invoke).Class);

    [Theory]
    [InlineData("Export")]
    [InlineData("Frobnicate")]
    [InlineData("")]
    public void An_unrecognized_control_needs_approval_never_a_guess(string name) =>
        Assert.Equal(ActionClass.ApprovalRequired, UiRiskPolicy.ClassifyInvoke(El(name), UiOperation.Invoke).Class);

    [Fact]
    public void Danger_always_wins_over_a_navigation_word_and_denials_win_over_everything()
    {
        Assert.Equal(ActionClass.ApprovalRequired, UiRiskPolicy.ClassifyInvoke(El("Play and delete"), UiOperation.Invoke).Class);
        Assert.Equal(ActionClass.ApprovalRequired, UiRiskPolicy.ClassifyInvoke(El("Search and send"), UiOperation.Invoke).Class);
        Assert.Equal(ActionClass.Deny, UiRiskPolicy.ClassifyInvoke(El("Play", enabled: false), UiOperation.Invoke).Class);
        Assert.Equal(ActionClass.Deny, UiRiskPolicy.ClassifyInvoke(El("Show password"), UiOperation.Invoke).Class);
        Assert.Equal(ActionClass.Deny, UiRiskPolicy.ClassifyInvoke(El("Terminal"), UiOperation.Invoke).Class);
        Assert.Equal(ActionClass.Deny, UiRiskPolicy.ClassifyInvoke(El("Go", automationId: "console-run"), UiOperation.Invoke).Class);
    }

    [Theory]
    [InlineData("Search", "Edit", "", "", ActionClass.LowRisk)]
    [InlineData("Filter", "Edit", "", "", ActionClass.LowRisk)]
    [InlineData("Find", "Edit", "", "", ActionClass.LowRisk)]
    [InlineData("بحث", "Edit", "", "", ActionClass.LowRisk)]
    [InlineData("What do you want to play?", "Edit", "search-box", "", ActionClass.LowRisk)]
    [InlineData("Message", "Edit", "", "", ActionClass.ApprovalRequired)]
    [InlineData("Message #general", "Edit", "", "Chat", ActionClass.ApprovalRequired)]
    [InlineData("Search messages", "Edit", "", "Compose message", ActionClass.ApprovalRequired)]
    [InlineData("Email body", "Edit", "", "", ActionClass.ApprovalRequired)]
    [InlineData("Subject", "Edit", "", "", ActionClass.ApprovalRequired)]
    [InlineData("Text editor", "Document", "", "", ActionClass.ApprovalRequired)]
    [InlineData("Shipping address", "Edit", "", "", ActionClass.ApprovalRequired)]
    public void Typing_is_low_risk_only_in_a_plain_search_or_filter_field(string name, string type, string automationId, string context, ActionClass expected) =>
        Assert.Equal(expected, UiRiskPolicy.ClassifyText(El(name, type, UiPatterns.Value, automationId, context: context)).Class);

    [Theory]
    [InlineData("Password")]
    [InlineData("Enter your passcode")]
    [InlineData("Card number")]
    [InlineData("CVV")]
    [InlineData("API key")]
    [InlineData("Recovery key")]
    [InlineData("Terminal")]
    [InlineData("Command line")]
    [InlineData("PowerShell input")]
    public void Typing_into_credential_security_or_terminal_fields_is_denied(string name) =>
        Assert.Equal(ActionClass.Deny, UiRiskPolicy.ClassifyText(El(name, "Edit", UiPatterns.Value)).Class);

    [Fact]
    public void A_flagged_password_field_a_read_only_field_and_a_field_without_a_value_pattern_are_denied()
    {
        Assert.Equal(ActionClass.Deny, UiRiskPolicy.ClassifyText(El("Search", "Edit", UiPatterns.Value, password: true)).Class);
        Assert.Equal(ActionClass.Deny, UiRiskPolicy.ClassifyText(El("Search", "Edit", UiPatterns.Value, readOnly: true)).Class);
        Assert.Equal(ActionClass.Deny, UiRiskPolicy.ClassifyText(El("Search", "Edit", UiPatterns.Invoke)).Class);
        Assert.Equal(ActionClass.Deny, UiRiskPolicy.ClassifyText(El("Search", "Edit", UiPatterns.Value, enabled: false)).Class);
    }

    [Fact]
    public void Replay_is_not_mistaken_for_a_terminal_and_short_words_match_whole_words_only()
    {
        Assert.Equal(ActionClass.ApprovalRequired, UiRiskPolicy.ClassifyInvoke(El("Replay"), UiOperation.Invoke).Class);
        Assert.Equal(ActionClass.ApprovalRequired, UiRiskPolicy.ClassifyInvoke(El("Bookmarks"), UiOperation.Invoke).Class);
    }
}

public class UiInspectionTests
{
    private static LlmResponse Call(string tool, string args) => new(null, [new ToolCall("c1", tool, args)], "t/model");

    private static LlmResponse Say(string text) => new(text, [], "t/model");

    internal static async Task<string> Run(Harness h, string tool, string args)
    {
        var brain = new BrainService(new ScriptLlm(Call(tool, args), Say("ok")), h.Registry, new AutoGate(false));
        await brain.RespondAsync("go");
        return brain.History.Last(m => m.Role == ChatRole.Tool).Content!;
    }

    [Fact]
    public async Task Inspection_is_bounded_ordered_and_exposes_only_opaque_ids()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify Premium", "Spotify");
        var elements = Enumerable.Range(0, 60).Select(i => DesktopRig.Element(i.ToString(), $"Item {i:00}", "ListItem", UiPatterns.SelectionItem, automationId: $"auto-secret-{i}")).ToList();
        elements.Add(DesktopRig.Element("p", "Play", automationId: "play-btn-internal"));
        elements.Add(DesktopRig.Element("o", "Hidden thing", offscreen: true));
        elements.Add(DesktopRig.Element("e", "Search", "Edit", UiPatterns.Value, automationId: "search-internal"));
        rig.Tree(window, [.. elements]);
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);

        var json = await Run(h, "inspect_window_ui", "{\"target\":\"Spotify\"}");
        using var all = JsonDocument.Parse(json);
        Assert.Equal(DesktopControl.MaxElementsListed, all.RootElement.GetProperty("elements").GetArrayLength());
        Assert.DoesNotContain("auto-secret", json);
        Assert.DoesNotContain("play-btn-internal", json);
        Assert.DoesNotContain("Hidden thing", json);
        Assert.DoesNotContain(window.Handle.ToString(), json);
        Assert.Matches("el-[0-9a-f]{8}-[0-9a-f]{8}", json);

        var play = await Run(h, "inspect_window_ui", "{\"target\":\"Spotify\",\"query\":\"play\"}");
        using var filtered = JsonDocument.Parse(play);
        Assert.Equal("Play", filtered.RootElement.GetProperty("elements")[0].GetProperty("name").GetString());
        Assert.Equal(1, filtered.RootElement.GetProperty("matches").GetInt32());
        Assert.Contains("click", play);
    }

    [Fact]
    public async Task Finding_prefers_exact_names_filters_by_type_and_flags_ambiguity()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Some App", "mystery");
        rig.Tree(
            window,
            DesktopRig.Element("1", "Export"),
            DesktopRig.Element("2", "Export"),
            DesktopRig.Element("3", "Export options", "MenuItem"),
            DesktopRig.Element("4", "Export notes", "Edit", UiPatterns.Value));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);

        using var found = JsonDocument.Parse(await Run(h, "find_ui_element", "{\"target\":\"mystery\",\"query\":\"export\"}"));
        Assert.Equal(4, found.RootElement.GetProperty("matches").GetInt32());
        Assert.Contains("do not guess", found.RootElement.GetProperty("note").GetString());
        var ids = found.RootElement.GetProperty("elements").EnumerateArray().Select(e => e.GetProperty("id").GetString()).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());

        using var edits = JsonDocument.Parse(await Run(h, "find_ui_element", "{\"target\":\"mystery\",\"query\":\"export\",\"type\":\"edit\"}"));
        Assert.Equal(1, edits.RootElement.GetProperty("matches").GetInt32());
    }

    [Fact]
    public async Task An_application_that_exposes_nothing_is_reported_honestly()
    {
        var rig = new DesktopRig();
        rig.Add("Custom Canvas App", "mystery");
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var json = await Run(h, "inspect_window_ui", "{\"target\":\"mystery\"}");
        Assert.Contains("few or no accessible controls", json);
        Assert.Contains("\"elements\":[]", json);
    }

    [Fact]
    public async Task Restricted_or_missing_windows_cannot_be_inspected()
    {
        var rig = new DesktopRig();
        var shell = rig.Add("Windows PowerShell", "powershell");
        rig.Tree(shell, DesktopRig.Element("0", "Run"));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        Assert.Contains("protected", await Run(h, "inspect_window_ui", "{\"target\":\"PowerShell\"}"));
        Assert.Contains("window", await Run(h, "inspect_window_ui", "{\"target\":\"win-deadbeef\"}"));
    }

    [Fact]
    public async Task The_read_only_window_tools_return_bounded_results_without_handles_or_pids()
    {
        var rig = new DesktopRig();
        for (var i = 0; i < 25; i++)
        {
            rig.Add($"Window {i}", $"proc{i}");
        }

        var active = rig.Add("Active one", "Spotify");
        rig.Windows.ForegroundHandle = active.Handle;
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);

        var open = await Run(h, "list_open_applications", "{}");
        Assert.True(JsonDocument.Parse(open).RootElement.GetProperty("applications").GetArrayLength() <= DesktopControl.MaxApplicationsListed);
        var windows = await Run(h, "list_application_windows", "{}");
        Assert.True(JsonDocument.Parse(windows).RootElement.GetProperty("windows").GetArrayLength() <= DesktopControl.MaxWindowsListed);
        Assert.DoesNotContain("pid", windows, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(active.Handle.ToString(), windows);

        var current = await Run(h, "get_active_window", "{}");
        Assert.Equal("Active one", JsonDocument.Parse(current).RootElement.GetProperty("title").GetString());
        var info = await Run(h, "get_window_info", "{\"target\":\"Spotify\"}");
        Assert.Equal("Spotify", JsonDocument.Parse(info).RootElement.GetProperty("application").GetString());

        rig.Windows.ForegroundHandle = 0;
        Assert.Contains("protected or system", await Run(h, "get_active_window", "{}"));
    }

    [Fact]
    public void There_is_no_generic_keyboard_mouse_or_coordinate_tool_and_no_handle_or_pid_parameter()
    {
        using var h = new Harness(desktop: new DesktopRig().Desktop);
        // The one sanctioned exception is the owner-approved Control Expansion fallback (input_fallback): bound to one window id that
        // must be in front, bounds-checked, approval-gated and blocked on system surfaces. Everything else stays as strict as before.
        var names = h.Registry.Tools.Where(t => t.Name != "input_fallback").Select(t => t.Name).ToArray();
        foreach (var forbidden in new[] { "click_at", "press_key", "type_anywhere", "send_keys", "mouse", "move_cursor" })
        {
            Assert.DoesNotContain(names, n => n.Contains(forbidden, StringComparison.OrdinalIgnoreCase));
        }

        var parameters = h.Registry.Tools.Where(t => t.Name != "input_fallback").SelectMany(t => t.Parameters).Select(p => p.Name).ToArray();
        foreach (var forbidden in new[] { "x", "y", "hwnd", "handle", "pid", "key", "keys", "coordinates", "command", "automation_id" })
        {
            Assert.DoesNotContain(forbidden, parameters);
        }
    }
}

public class UiActionTests
{
    private static LlmResponse Call(string tool, string args) => new(null, [new ToolCall("c1", tool, args)], "t/model");

    private static LlmResponse Say(string text) => new(text, [], "t/model");

    private sealed class CapturingGate(bool approve, Action? beforeAnswer = null) : IApprovalGate
    {
        public readonly List<ApprovalRequest> Requests = [];

        public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            beforeAnswer?.Invoke();
            return Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, approve));
        }
    }

    private static (DesktopRig Rig, NativeWindow Window) MediaApp()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify Premium", "Spotify");
        rig.Tree(
            window,
            DesktopRig.Element("0", "Play"),
            DesktopRig.Element("1", "Library", "TabItem", UiPatterns.SelectionItem),
            DesktopRig.Element("2", "Sidebar", "TreeItem", UiPatterns.ExpandCollapse),
            DesktopRig.Element("3", "Send"),
            DesktopRig.Element("4", "Export"),
            DesktopRig.Element("5", "Search", "Edit", UiPatterns.Value, automationId: "search-input"),
            DesktopRig.Element("6", "Message", "Edit", UiPatterns.Value, context: "Chat"),
            DesktopRig.Element("7", "Password", "Edit", UiPatterns.Value, password: true),
            DesktopRig.Element("8", "Mute", "Button", UiPatterns.Invoke, enabled: false),
            DesktopRig.Element("9", "Terminal", "Edit", UiPatterns.Value));
        return (rig, window);
    }

    private static string IdOf(DesktopRig rig, string name) =>
        rig.Desktop.Elements(rig.Desktop.Windows().First()).First(e => e.Name == name).Id;

    private static string Audit(Harness h, string field) =>
        string.Join(",", h.AuditLines.Select(l => JsonDocument.Parse(l).RootElement).Where(a => a.GetProperty("record").GetString() == "intent").Select(a => a.GetProperty(field).GetString()));

    [Fact]
    public async Task Controls_can_be_targeted_by_name_and_the_same_safety_rules_apply()
    {
        var (rig, _) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new AutoGate(false);
        await new BrainService(new ScriptLlm(Call("invoke_ui_element", "{\"target\":\"Spotify\",\"name\":\"play\"}"), Say("ok")), h.Registry, gate).RespondAsync("play");
        await new BrainService(new ScriptLlm(Call("invoke_ui_element", "{\"target\":\"Spotify\",\"name\":\"Library\"}"), Say("ok")), h.Registry, gate).RespondAsync("library");
        Assert.Equal(0, gate.Asked);
        Assert.Equal(["Invoke Play", "Select Library"], rig.Ui.Actions);

        var deny = new AutoGate(true);
        await new BrainService(new ScriptLlm(Call("invoke_ui_element", "{\"target\":\"Spotify\",\"name\":\"Send\"}"), Say("ok")), h.Registry, deny).RespondAsync("send");
        Assert.Equal(1, deny.Asked);
    }

    [Fact]
    public async Task Duplicate_names_return_a_shortlist_and_nothing_is_done()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Some App", "mystery");
        rig.Tree(window, DesktopRig.Element("1", "Next"), DesktopRig.Element("2", "Next"));
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new AutoGate(true);
        var llm = new ScriptLlm(Call("invoke_ui_element", "{\"target\":\"mystery\",\"name\":\"Next\"}"), Say("which one?"));
        await new BrainService(llm, h.Registry, gate).RespondAsync("next");
        Assert.Empty(rig.Ui.Actions);
        Assert.Equal(0, gate.Asked);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task Unknown_names_and_terminal_fields_are_refused_without_audit_or_action()
    {
        var (rig, _) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new AutoGate(true);
        await new BrainService(new ScriptLlm(Call("invoke_ui_element", "{\"target\":\"Spotify\",\"name\":\"Nonexistent\"}"), Say("no")), h.Registry, gate).RespondAsync("x");
        await new BrainService(new ScriptLlm(Call("set_ui_text", "{\"target\":\"Spotify\",\"name\":\"Terminal\",\"text\":\"dir\"}"), Say("no")), h.Registry, gate).RespondAsync("y");
        Assert.Empty(rig.Ui.Actions);
        Assert.Equal(0, gate.Asked);
    }

    [Fact]
    public async Task Media_and_navigation_controls_run_without_a_tap_through_the_protected_path()
    {
        var (rig, _) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        foreach (var name in new[] { "Play", "Library", "Sidebar" })
        {
            var gate = new AutoGate(false);
            await new BrainService(new ScriptLlm(Call("invoke_ui_element", $"{{\"element\":\"{IdOf(rig, name)}\"}}"), Say("ok")), h.Registry, gate).RespondAsync("do it");
            Assert.Equal(0, gate.Asked);
        }

        Assert.Equal(["Invoke Play", "Select Library", "ExpandCollapse Sidebar"], rig.Ui.Actions);
        Assert.Equal("InvokeUiElement,InvokeUiElement,InvokeUiElement", Audit(h, "capability"));
        Assert.Equal(3, h.Scalars("SELECT json_extract(json, '$.state') FROM tasks").Count(s => s == "SUCCEEDED"));
        Assert.Equal(3, h.Scalars("SELECT state FROM executions").Count(s => s == "completed"));
    }

    [Theory]
    [InlineData("Send")]
    [InlineData("Export")]
    public async Task Consequential_or_unrecognized_controls_need_approval_and_a_denial_has_zero_effect(string name)
    {
        var (rig, _) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var denied = new CapturingGate(false);
        await new BrainService(new ScriptLlm(Call("invoke_ui_element", $"{{\"element\":\"{IdOf(rig, name)}\"}}"), Say("ok")), h.Registry, denied).RespondAsync("do it");
        Assert.Equal($"Press \"{name}\" in Spotify", Assert.Single(denied.Requests).Description);
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);

        var approved = new CapturingGate(true);
        await new BrainService(new ScriptLlm(Call("invoke_ui_element", $"{{\"element\":\"{IdOf(rig, name)}\"}}"), Say("ok")), h.Registry, approved).RespondAsync("do it");
        Assert.Single(approved.Requests);
        Assert.Equal([$"Invoke {name}"], rig.Ui.Actions);
        Assert.Equal("InvokeUiElement", Audit(h, "capability"));
    }

    [Fact]
    public async Task An_approval_cannot_authorize_a_control_that_changed_before_the_action()
    {
        var (rig, window) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var id = IdOf(rig, "Export");
        // Between the owner's approval and the action, the button becomes a different control.
        var gate = new CapturingGate(true, () => rig.Ui.Trees[window.Handle][4] = DesktopRig.Element("4", "Delete all"));
        var brain = new BrainService(new ScriptLlm(Call("invoke_ui_element", $"{{\"element\":\"{id}\"}}"), Say("ok")), h.Registry, gate);
        await brain.RespondAsync("press export");

        Assert.Single(gate.Requests);
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
        Assert.Contains("isn't available", brain.History.Last(m => m.Role == ChatRole.Tool).Content!);
    }

    [Fact]
    public async Task Unknown_stale_foreign_and_disabled_elements_are_refused_before_anything_happens()
    {
        var (rig, _) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new AutoGate(true);
        foreach (var id in new[] { "el-00000000-00000000", "not-an-id", IdOf(rig, "Mute"), $"el-{rig.Desktop.Windows().First().Id[4..]}-ffffffff" })
        {
            await new BrainService(new ScriptLlm(Call("invoke_ui_element", $"{{\"element\":\"{id}\"}}"), Say("x")), h.Registry, gate).RespondAsync("do it");
        }

        Assert.Equal(0, gate.Asked);
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task Typing_into_a_search_field_is_direct_and_the_typed_text_is_not_in_the_audit()
    {
        var (rig, _) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new AutoGate(false);
        await new BrainService(new ScriptLlm(Call("set_ui_text", $"{{\"element\":\"{IdOf(rig, "Search")}\",\"text\":\"rock\"}}"), Say("ok")), h.Registry, gate).RespondAsync("اكتب rock في البحث");

        Assert.Equal(0, gate.Asked);
        Assert.Equal(["SetText Search = rock"], rig.Ui.Actions);
        var audit = string.Join("\n", h.AuditLines);
        Assert.DoesNotContain("rock", audit);
        Assert.Contains("text of 4 characters", audit);
        Assert.Equal("SetUiText", Audit(h, "capability"));
    }

    [Fact]
    public async Task Typing_a_message_needs_approval_shows_the_text_and_never_presses_send()
    {
        var (rig, _) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new CapturingGate(true);
        await new BrainService(new ScriptLlm(Call("set_ui_text", $"{{\"element\":\"{IdOf(rig, "Message")}\",\"text\":\"hello team\"}}"), Say("typed")), h.Registry, gate).RespondAsync("write hello");

        Assert.Equal("Type \"hello team\" into the \"Message\" field in Spotify", Assert.Single(gate.Requests).Description);
        Assert.Equal(["SetText Message = hello team"], rig.Ui.Actions);
        Assert.DoesNotContain(rig.Ui.Actions, a => a.Contains("Send"));
    }

    [Theory]
    [InlineData("Password")]
    [InlineData("Terminal")]
    public async Task Credential_and_terminal_fields_are_refused_without_even_asking(string field)
    {
        var (rig, _) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var gate = new CapturingGate(true);
        await new BrainService(new ScriptLlm(Call("set_ui_text", $"{{\"element\":\"{IdOf(rig, field)}\",\"text\":\"secret\"}}"), Say("x")), h.Registry, gate).RespondAsync("type it");
        Assert.Empty(gate.Requests);
        Assert.Empty(rig.Ui.Actions);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public void Text_with_control_characters_or_excess_length_is_rejected_by_validation()
    {
        var (rig, _) = MediaApp();
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var id = IdOf(rig, "Search");
        Assert.False(h.Registry.Validate(new ToolCall("1", "set_ui_text", $"{{\"element\":\"{id}\",\"text\":\"a\\nb\"}}")) is ToolValidation.Valid);
        Assert.False(h.Registry.Validate(new ToolCall("1", "set_ui_text", $"{{\"element\":\"{id}\",\"text\":\"{new string('x', 301)}\"}}")) is ToolValidation.Valid);
        Assert.Empty(rig.Ui.Actions);
    }

    [Fact]
    public void Controls_in_protected_windows_cannot_be_reached_at_all()
    {
        var rig = new DesktopRig();
        var shell = rig.Add("Windows PowerShell", "powershell");
        rig.Tree(shell, DesktopRig.Element("0", "Run", "Button"));
        var uac = rig.Add("User Account Control", "consent");
        rig.Tree(uac, DesktopRig.Element("0", "Yes"));
        Assert.Empty(rig.Desktop.Windows());
        Assert.IsType<ElementResolution.WindowGone>(rig.Desktop.ResolveElement("el-00000000-00000000"));
        Assert.Empty(rig.Ui.Actions);
    }

    [Fact]
    public async Task An_authorization_of_the_wrong_kind_or_for_another_control_never_passes_policy()
    {
        var (rig, _) = MediaApp();
        var ledger = new OwnerApprovalLedger();
        var catalog = rig.Catalog;
        var policy = new LocalOwnerPolicy(ledger, catalog, rig.Desktop);
        LocalCapabilityInvocation Invoke(string name) => LocalCapabilityInvocation.From(LocalCapabilityKind.InvokeUiElement, IdOf(rig, name), catalog)!;
        CapabilityPolicyRequest Request(TaskId task, LocalCapabilityInvocation invocation) =>
            new(task, OperationId.Create("op-1"), OperationAttemptId.Create("att-1"), invocation, ActorIdentity.ForAgent(AgentId.Create("jarvis")), PrincipalId.Create("owner-local"), EvidenceReference.Create("intent"));

        // An owner approval where policy says "low-risk" is the wrong kind of authority, and so is a standing grant where the owner is required.
        var one = TaskId.Create("t-1");
        ledger.Issue(one, Invoke("Play"));
        Assert.IsType<CapabilityPolicyDecision.Deny>(await policy.DecideAsync(Request(one, Invoke("Play"))));
        var two = TaskId.Create("t-2");
        ledger.IssuePolicyGrant(two, Invoke("Send"));
        Assert.IsType<CapabilityPolicyDecision.Deny>(await policy.DecideAsync(Request(two, Invoke("Send"))));

        // The right kind for the right control passes exactly once; the same authority cannot be moved to another control.
        var three = TaskId.Create("t-3");
        ledger.IssuePolicyGrant(three, Invoke("Play"));
        Assert.IsType<CapabilityPolicyDecision.Deny>(await policy.DecideAsync(Request(three, Invoke("Library"))));
        Assert.IsType<CapabilityPolicyDecision.Allow>(await policy.DecideAsync(Request(three, Invoke("Play"))));
        Assert.IsType<CapabilityPolicyDecision.Deny>(await policy.DecideAsync(Request(three, Invoke("Play"))));

        var four = TaskId.Create("t-4");
        ledger.Issue(four, Invoke("Send"));
        Assert.IsType<CapabilityPolicyDecision.Allow>(await policy.DecideAsync(Request(four, Invoke("Send"))));
    }

    [Fact]
    public async Task Recent_element_reads_are_reused_but_the_enforcement_point_always_reads_the_live_window()
    {
        var rig = new DesktopRig(elementCacheLifetime: TimeSpan.FromHours(1));
        var window = rig.Add("Spotify Premium", "Spotify");
        rig.Tree(window, DesktopRig.Element("0", "Play"), DesktopRig.Element("1", "Export"), DesktopRig.Element("2", "Library", "TabItem", UiPatterns.SelectionItem));
        var info = rig.Desktop.Windows().Single();
        rig.Desktop.Elements(info);
        rig.Desktop.Elements(info);
        Assert.Equal(1, rig.Ui.DescribeCalls);
        rig.Desktop.InvalidateElements();
        rig.Desktop.Elements(info);
        Assert.Equal(2, rig.Ui.DescribeCalls);

        // The read-only steps may use a very recent read, so the tool still sees the old "Export" after the change, but Policy's
        // twin check at the runtime reads the live window: the changed control is refused and nothing is operated.
        using var h = new Harness(rig.Processes, desktop: rig.Desktop);
        var id = rig.Desktop.Elements(info).First(e => e.Name == "Export").Id;
        var gate = new CapturingGate(true, () => rig.Ui.Trees[window.Handle][1] = DesktopRig.Element("1", "Delete all"));
        await new BrainService(new ScriptLlm(Call("invoke_ui_element", $"{{\"element\":\"{id}\"}}"), Say("x")), h.Registry, gate).RespondAsync("press export");
        Assert.Single(gate.Requests);
        Assert.Empty(rig.Ui.Actions);
        Assert.Equal(["Delete all"], rig.Ui.Trees[window.Handle].Where(e => e.Key == "1").Select(e => e.Name));
    }

    [Fact]
    public void Window_kinds_and_close_kinds_have_fixed_authority_kinds()
    {
        var ledger = new OwnerApprovalLedger();
        var focus = LocalCapabilityInvocation.From(LocalCapabilityKind.FocusWindow, "win-aaaaaaaa")!;
        var close = LocalCapabilityInvocation.From(LocalCapabilityKind.CloseWindow, "win-aaaaaaaa")!;
        var all = LocalCapabilityInvocation.From(LocalCapabilityKind.CloseAllWindows, "Visual Studio Code|3")!;
        Assert.Throws<InvalidOperationException>(() => ledger.Issue(TaskId.Create("t"), focus));
        Assert.Throws<InvalidOperationException>(() => ledger.IssuePolicyGrant(TaskId.Create("t"), close));
        Assert.Throws<InvalidOperationException>(() => ledger.IssuePolicyGrant(TaskId.Create("t"), all));
        Assert.Null(LocalCapabilityInvocation.From(LocalCapabilityKind.CloseAllWindows, "Visual Studio Code|1"));
        Assert.Null(LocalCapabilityInvocation.From(LocalCapabilityKind.FocusWindow, "12345"));
        Assert.Null(LocalCapabilityInvocation.From(LocalCapabilityKind.InvokeUiElement, "el-xyz"));
        Assert.Null(LocalCapabilityInvocation.From(LocalCapabilityKind.SetUiText, "el-00000000-00000000\n"));
        Assert.NotNull(LocalCapabilityInvocation.From(LocalCapabilityKind.SetUiText, "el-00000000-00000000\nhello"));
    }
}
