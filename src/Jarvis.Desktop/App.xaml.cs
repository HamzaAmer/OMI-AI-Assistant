using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Jarvis.Shell;

namespace Jarvis.Desktop;

public partial class App : System.Windows.Application
{
    private ShellHost? _host;
    private MainWindow? _window;
    private int _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            // A presentation fault never takes the shell (or the runtime behind it) down; it is recorded for diagnosis (type and
            // location only, no content), bounded in size.
            args.Handled = true;
            try
            {
                var path = Path.Combine(Jarvis.Infrastructure.Runtime.LocalRuntime.DefaultDataDirectory(Environment.GetEnvironmentVariable), "desktop-errors.log");
                if (!File.Exists(path) || new FileInfo(path).Length < 64 * 1024)
                {
                    var top = args.Exception.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
                    File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss} {args.Exception.GetType().Name}: {args.Exception.Message} @ {top}{Environment.NewLine}");
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // Diagnostics are best effort.
            }
        };

        var dispatcher = new WpfDispatcher(Dispatcher);
        _host = ShellHost.Create(dispatcher, Environment.GetEnvironmentVariable, out var problem);
        if (_host is null)
        {
            MessageBox.Show(problem ?? "JARVIS could not start.", "JARVIS", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var model = new MainViewModel(_host.Core, _host.Settings);
        _window = new MainWindow(model, useTray: true);
        var minimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        if (!minimized)
        {
            _window.Show();
        }

        var selfTest = SelfTest.FromArguments(e.Args);
        if (selfTest is not null)
        {
            _ = Task.Run(() => selfTest.RunAsync(model, _window, Dispatcher));
        }
    }

    /// <summary>Exits for real: stops the runtime (Telegram included), releases the single-instance lock and ends the process.</summary>
    public void RequestExit()
    {
        if (System.Threading.Interlocked.Exchange(ref _exiting, 1) == 1)
        {
            return;
        }

        _window?.ExitApplication();
        try
        {
            if (_host is not null)
            {
                Task.Run(async () => await _host.DisposeAsync()).Wait(TimeSpan.FromSeconds(5));
            }
        }
        catch (AggregateException)
        {
            // Closing must never hang.
        }

        Shutdown();
    }
}
