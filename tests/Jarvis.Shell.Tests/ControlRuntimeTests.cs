using Jarvis.Runtime;

namespace Jarvis.Shell.Tests;

/// <summary>Control Expansion lives in the always-on runtime: it works with no Desktop connected and with the provider down.</summary>
public class ControlRuntimeTests
{
    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jarvis-ctl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Fact]
    public async Task The_production_runtime_answers_trivial_control_commands_with_no_desktop_and_no_provider()
    {
        var directory = TempDirectory();
        try
        {
            // No keys in the environment: the provider is unavailable, and no Desktop client is connected to this runtime.
            using var build = RuntimeComposition.Build(_ => null, directory, _ => { });
            var brain = build.Parts.Brain;

            var tabs = await brain.RespondAsync("list tabs");
            var downloads = await brain.RespondAsync("downloads");
            var network = await brain.RespondAsync("network status");
            var arabic = await brain.RespondAsync("اعرض التابات");

            Assert.Contains("browser", tabs.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("No downloads.", downloads.Text);
            Assert.True(
                network.Text.Contains("internet", StringComparison.OrdinalIgnoreCase) || network.Text.Contains("network", StringComparison.OrdinalIgnoreCase),
                network.Text);
            Assert.Contains("المتصفح", arabic.Text);
            Assert.DoesNotContain("AI", tabs.Text, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task The_production_runtime_keeps_the_browser_profile_inside_its_own_private_data_folder()
    {
        var directory = TempDirectory();
        try
        {
            using var build = RuntimeComposition.Build(_ => null, directory, _ => { });
            await build.Parts.Brain.RespondAsync("list tabs");

            // Nothing is launched by a read, and nothing of the owner's everyday browser is touched or created.
            Assert.False(Directory.Exists(Path.Combine(directory, "browser-profile")));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
