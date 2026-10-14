using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Desktop;

namespace Jarvis.Infrastructure.Control;

/// <summary>Builds the real set of Control Expansion backends for one runtime.</summary>
public static class ControlBackends
{
    /// <summary>The environment switch that runs the JARVIS browser without a visible window (for unattended validation only).</summary>
    public const string HeadlessVariable = "JARVIS_BROWSER_HEADLESS";

    public static ControlSuite CreateDefault(ComputerControl computer, DesktopControl desktop, string dataDirectory)
    {
        var suite = new ControlSuite(computer, desktop);
        var runner = new SystemControlProcessRunner();
        var headless = Environment.GetEnvironmentVariable(HeadlessVariable) == "1";

        // The dedicated JARVIS browser profile lives inside the runtime's own private data folder, apart from the owner's browsers.
        suite.With(new PlaywrightBrowserBackend(suite, Path.Combine(dataDirectory, "browser-profile"), headless))
            .With(new SoftwareBackend(runner))
            .With(new MediaBackend(suite.Refs))
            .With(new AudioBackend(suite.Refs))
            .With(new DisplayBackend(suite.Refs))
            .With(new NetworkBackend(suite.Refs, runner))
            .With(new DownloadBackend(suite))
            .With(new InputBackend(suite));
        return suite;
    }
}
