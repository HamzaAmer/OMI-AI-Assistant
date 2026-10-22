using Omi.Infrastructure.Runtime;
using Omi.Runtime;

namespace Omi.RuntimeHost;

/// <summary>
/// The always-on OMI runtime: a hidden background process in the owner's own session (so Computer Control keeps the interactive
/// desktop, the clipboard, UI Automation and per-user DPAPI). It has no window; clients (the Desktop) reach it over a local pipe.
/// Exit codes: 0 stopped normally, 1 crashed, 3 another runtime already owns this profile.
/// </summary>
internal static class Program
{
    private static async Task<int> Main()
    {
        // An installation made under the previous product name is carried over first: settings, data directory, folders.
        LegacyMigration.ApplyEnvironment();
        var dataDirectory = LegacyMigration.ResolveDataDirectory(Environment.GetEnvironmentVariable);
        LegacyMigration.MoveUserFolders();
        Directory.CreateDirectory(dataDirectory);
        var log = new RuntimeLog(Path.Combine(dataDirectory, "runtime.log"));
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            // Type only: an exception message could carry text from a command.
            log.Write("crash: " + (args.ExceptionObject as Exception)?.GetType().Name);
            Environment.Exit(1);
        };

        var app = RuntimeHostApp.Start(new RuntimeStartOptions { DataDirectory = dataDirectory, LayerVoiceEnvironment = true }, out var problem);
        if (app is null)
        {
            log.Write("not started: " + problem);
            return 3;
        }

        await app.StopRequested;
        await app.DisposeAsync();
        return 0;
    }
}
