using System.Text.RegularExpressions;
using Xunit;

namespace Omi.Shell.Tests;

/// <summary>
/// The Home screen is a layout decision that lives in XAML, so these read the view sources and assert the decisions the owner made:
/// Home is the Core and nothing else big; Agents and System keep the full panels; the composer is compact; the Core is the one voice
/// control; the rail's settings glyph can be seen. They check structure, never pixels.
/// </summary>
public class HomeLayoutContractTests
{
    private static string View(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Omi.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory!.FullName, "src", "Omi.Desktop", name));
    }

    [Fact]
    public void Home_does_not_render_a_permanent_agents_panel_or_telemetry_panel()
    {
        var home = View("HomeView.xaml");

        Assert.DoesNotContain("AgentRunsPanel", home);
        Assert.DoesNotContain("SystemTelemetryPanel", home);
        Assert.DoesNotContain("ProviderHealthPanel", home);
        Assert.DoesNotContain("PersonalContextPanel", home);
        Assert.DoesNotContain("Center.LoadMeters", home);
        Assert.DoesNotContain("Core.AgentRuns", home);
        Assert.Contains("OmiCoreControl", home);
        Assert.Contains("Center.CoreActivateCommand", home);
    }

    [Fact]
    public void Home_gives_the_core_the_workspace_with_no_side_columns_and_no_small_size_cap()
    {
        var home = View("HomeView.xaml");

        Assert.DoesNotContain("<ColumnDefinition", home);
        Assert.DoesNotContain("MaxWidth=\"540\"", home);
        Assert.DoesNotContain("MaxHeight=\"540\"", home);
        var cap = Regex.Match(home, "<local:OmiCoreControl[^>]*MaxHeight=\"(\\d+)\"", RegexOptions.Singleline);
        Assert.True(cap.Success && int.Parse(cap.Groups[1].Value) >= 700, "the Core must be allowed to grow well past its old 540 cap");
    }

    [Fact]
    public void Home_has_one_small_standby_control_bound_to_the_runtime_state()
    {
        var home = View("HomeView.xaml");

        Assert.Contains("Center.ToggleStandbyCommand", home);
        Assert.Contains("Center.VoiceInStandby", home);
        Assert.Contains("STANDBY", home);
        Assert.Contains("Center.CoreHint", home);
    }

    [Fact]
    public void The_agents_module_keeps_the_full_agent_runtime_surface()
    {
        var agents = View("AgentsView.xaml");
        var panel = View("AgentRunsPanel.xaml");
        var templates = View("Templates.xaml");

        Assert.Contains("AgentRunsPanel", agents);
        Assert.Contains("Core.AgentRuns", panel);
        Assert.Contains("PauseResumeCommand", templates);
        Assert.Contains("CancelCommand", templates);
        Assert.Contains("{Binding CurrentStep", templates);
        Assert.Contains("{Binding ProgressText", templates);
        Assert.Contains("{Binding Origin}", templates);
        Assert.Contains("{Binding Result}", templates);
        Assert.Contains("{Binding LatestEvent", templates);
    }

    [Fact]
    public void The_system_module_keeps_the_real_telemetry()
    {
        var system = View("SystemView.xaml");
        var telemetry = View("SystemTelemetryPanel.xaml");

        Assert.Contains("SystemTelemetryPanel", system);
        Assert.Contains("Center.LoadMeters", telemetry);
        Assert.Contains("Center.EnvironmentMeters", telemetry);
    }

    [Fact]
    public void The_composer_stays_compact_and_carries_no_duplicate_voice_controls()
    {
        var bar = View("CommandBar.xaml");

        var cap = Regex.Match(bar, "x:Name=\"ComposerBox\"[^>]*MaxHeight=\"(\\d+)\"", RegexOptions.Singleline);
        Assert.True(cap.Success && int.Parse(cap.Groups[1].Value) <= 64, "the composer must be a tightly bounded height");
        Assert.DoesNotContain("CoreActivateCommand", bar);
        Assert.DoesNotContain("Actions.Voice", bar);
        Assert.DoesNotContain("OnTalkDown", bar);
        Assert.Contains("Composer.SendCommand", bar);
        Assert.Contains("OnAttach", bar);
    }

    [Fact]
    public void The_voice_controls_that_left_Home_remain_in_the_voice_panel()
    {
        var voice = View("VoiceStatusPanel.xaml");

        Assert.Contains("Actions.VoiceToggle", voice);
        Assert.Contains("Actions.VoiceMute", voice);
        Assert.Contains("Actions.VoiceSleep", voice);
        Assert.Contains("Actions.VoiceStop", voice);
        Assert.Contains("Center.CoreActivateCommand", voice);
    }

    [Fact]
    public void The_top_bar_has_no_profile_button_and_keeps_settings()
    {
        var top = View("TopStatusBar.xaml");

        Assert.DoesNotContain("&#xE77B;", top);
        Assert.Contains("SettingsOpen", top);
    }

    [Fact]
    public void The_rail_settings_glyph_takes_its_foreground_from_the_toggle_so_it_is_visible()
    {
        var rail = View("CommandRail.xaml");

        // The settings control is a ToggleButton. A glyph that looks for a Button ancestor finds none and falls back to black.
        Assert.DoesNotContain("AncestorType=Button}", rail);
        Assert.Equal(2, Regex.Matches(rail, "AncestorType=ButtonBase").Count);
        Assert.Contains("<Setter Property=\"Foreground\" Value=\"{StaticResource DimBrush}\" />", rail);
        Assert.Contains("<Setter Property=\"Foreground\" Value=\"{StaticResource TextBrush}\" />", rail);
        Assert.Contains("<Setter Property=\"Foreground\" Value=\"{StaticResource AccentBrush}\" />", rail);
    }

    [Fact]
    public void Settings_is_its_own_page_reached_from_the_rail_and_never_binds_a_secret_to_the_screen()
    {
        var rig = new CcRig();
        rig.Center.SelectCommand.Execute("Settings");
        Assert.True(rig.Center.IsSettings);
        Assert.False(rig.Center.IsHome);

        Assert.Contains("<local:SettingsView", View("MainWindow.xaml"));
        Assert.Contains("Center.IsSettings", View("MainWindow.xaml"));
        Assert.Contains("CommandParameter=\"Settings\"", View("CommandRail.xaml"));

        var page = View("SettingsView.xaml");
        Assert.DoesNotContain("Password=\"{Binding", page);
        Assert.Contains("Visibility=\"{Binding Secret", page);
        Assert.Contains("Visibility=\"{Binding Plain", page);
        Assert.Contains("SaveCommand", page);
        Assert.Contains("CopyFromEnvironmentCommand", page);
        Assert.Contains("OnExport", page);
        Assert.Contains("OnRestore", page);
    }

    [Fact]
    public void The_core_has_a_hit_surface_so_a_click_reaches_its_command()
    {
        var core = View("OmiCoreControl.cs");

        // Every drawn layer is IsHitTestVisible = false; the transparent disc is the only thing a click can land on.
        Assert.Contains("Fill = Brushes.Transparent", core);
    }
}
