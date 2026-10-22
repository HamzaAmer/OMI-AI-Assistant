using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Omi.Ipc;
using Omi.Shell;

namespace Omi.Desktop;

/// <summary>
/// The Desktop is a client of the always-on OMI runtime. It owns no runtime: it connects to the running one (or asks for one to be
/// started), shows what the runtime reports, and sends the owner's requests. Closing it never stops OMI.
/// </summary>
public partial class App : System.Windows.Application
{
    private Mutex? _uiLock;
    private RemoteRuntime? _runtime;
    private MainWindow? _window;
    private string _dataDirectory = string.Empty;
    private int _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Omi.Infrastructure.Runtime.LegacyMigration.ApplyEnvironment();
        _dataDirectory = Omi.Infrastructure.Runtime.LegacyMigration.ResolveDataDirectory(Environment.GetEnvironmentVariable);
        Directory.CreateDirectory(_dataDirectory);
        DispatcherUnhandledException += (_, args) =>
        {
            // A presentation fault never takes the shell (or the runtime behind it) down; it is recorded for diagnosis (type and
            // location only, no content), bounded in size.
            args.Handled = true;
            var top = args.Exception.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
            WriteLog("desktop-errors.log", $"{args.Exception.GetType().Name}: {args.Exception.Message} @ {top}");
        };

        // One Desktop window per profile. The runtime is a separate process with its own single-instance rule.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(_dataDirectory).ToUpperInvariant())))[..16];
        _uiLock = new Mutex(true, "Local\\OMI-desktop-ui-" + hash, out var first);
        if (!first)
        {
            Shutdown();
            return;
        }

        var launcherPath = ProcessRuntimeLauncher.Locate();
        var launcher = launcherPath is null ? null : new ProcessRuntimeLauncher(launcherPath);
        var (core, runtime) = RemoteShell.Create(new WpfDispatcher(Dispatcher), IpcProtocol.PipeName(_dataDirectory), launcher, line => WriteLog("desktop.log", line));
        _runtime = runtime;
        var model = new MainViewModel(core, new ShellSettingsStore(Path.Combine(_dataDirectory, "desktop-settings.json")), runtime, launcherPath, _dataDirectory);
        model.MigrateLegacyStartup();
        _window = new MainWindow(model, useTray: true);
        if (!e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase))
        {
            _window.Show();
        }

        var selfTest = SelfTest.FromArguments(e.Args);
        if (selfTest is not null)
        {
            _ = Task.Run(() => selfTest.RunAsync(model, _window, Dispatcher));
        }
    }

    private void WriteLog(string file, string line)
    {
        try
        {
            var path = Path.Combine(_dataDirectory, file);
            if (!File.Exists(path) || new FileInfo(path).Length < 64 * 1024)
            {
                File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // Diagnostics are best effort.
        }
    }

    /// <summary>Exits the Desktop only. The runtime (Telegram, memory, approvals) keeps running.</summary>
    public void RequestExit()
    {
        if (System.Threading.Interlocked.Exchange(ref _exiting, 1) == 1)
        {
            return;
        }

        _window?.ExitApplication();
        try
        {
            if (_runtime is not null)
            {
                Task.Run(async () => await _runtime.DisposeAsync()).Wait(TimeSpan.FromSeconds(3));
            }
        }
        catch (AggregateException)
        {
            // Closing must never hang.
        }

        try
        {
            _uiLock?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Released with the process.
        }

        Shutdown();
    }

    /// <summary>The owner's explicit "stop everything": asks the runtime to stop (Telegram included), then closes the Desktop.</summary>
    public void StopOmiCompletely()
    {
        var answer = MessageBox.Show(
            "Stop OMI completely? Telegram and background commands will stop until OMI is started again.",
            "OMI",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            _runtime?.StopRuntimeAsync().Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The runtime may already be gone.
        }

        RequestExit();
    }

    public void RestartRuntime() => _ = _runtime?.RestartRuntimeAsync();
}
