using Jarvis.Application.Ports;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Platform;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.Telegram;

namespace Jarvis.Host;

/// <summary>The JARVIS composition root: it wires real adapters to the Application ports and runs local commands.</summary>
public static class Program
{
    public static int Main(string[] args)
    {
        // Composition: the only place that knows which concrete adapters are used.
        IClock clock = new SystemClock();
        ISystemStatusProvider systemStatus = new WindowsSystemStatusProvider();

        if (args is ["chat"])
        {
            WarmUpApplicationCatalog();
            Console.InputEncoding = System.Text.Encoding.UTF8;
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var cancel = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancel.Cancel();
            };
            return ChatCommand
                .RunAsync(
                    Environment.GetEnvironmentVariable,
                    settings => LlmClientFactory.Create(http, settings),
                    systemStatus,
                    () => LocalRuntime.Create(LocalRuntime.DefaultDataDirectory(Environment.GetEnvironmentVariable)).Executor,
                    Console.In,
                    Console.Out,
                    Console.Error,
                    cancel.Token)
                .GetAwaiter()
                .GetResult();
        }

        if (args is ["telegram"])
        {
            using var instance = RuntimeInstanceLock.TryAcquire(LocalRuntime.DefaultDataDirectory(Environment.GetEnvironmentVariable));
            if (instance is null)
            {
                Console.Error.WriteLine("Another JARVIS runtime (the desktop app or another host) is already running for this profile.");
                return 3;
            }

            WarmUpApplicationCatalog();
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var cancel = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancel.Cancel();
            };
            return TelegramCommand
                .RunAsync(
                    Environment.GetEnvironmentVariable,
                    settings => LlmClientFactory.Create(http, settings),
                    settings => new TelegramBotApi(settings.Token),
                    systemStatus,
                    () => LocalRuntime.Create(LocalRuntime.DefaultDataDirectory(Environment.GetEnvironmentVariable)),
                    TimeProvider.System,
                    Console.Out,
                    Console.Error,
                    cancel.Token)
                .GetAwaiter()
                .GetResult();
        }

        if (args is ["tasks"])
        {
            var database = new SqliteDatabase(Path.Combine(LocalRuntime.DefaultDataDirectory(Environment.GetEnvironmentVariable), "jarvis.db"));
            Console.WriteLine("JARVIS v0.1");
            Console.WriteLine();
            Console.WriteLine(TaskReport.Create(database));
            return 0;
        }

        return Run(args, clock, systemStatus, Console.Out, Console.Error);
    }

    /// <summary>Discovers the installed applications in the background at startup, so the first "open Spotify" does not wait for it.</summary>
    private static void WarmUpApplicationCatalog() => _ = Task.Run(ApplicationCatalog.Default.Refresh);

    public static int Run(string[] args, IClock clock, ISystemStatusProvider systemStatus, TextWriter output, TextWriter error)
    {
        output.WriteLine("JARVIS v0.1");
        output.WriteLine();

        switch (args)
        {
            case ["status"]:
                try
                {
                    var status = systemStatus.Read();
                    var at = DateTimeOffset.FromUnixTimeMilliseconds(clock.Now().Value);
                    output.WriteLine($"Time (UTC): {at:yyyy-MM-dd HH:mm:ss}");
                    output.WriteLine(SystemStatusFormatter.Format(status));
                    return 0;
                }
                catch (Exception failure) when (failure is PlatformNotSupportedException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    error.WriteLine($"status failed: {failure.Message}");
                    return 1;
                }

            case []:
                PrintHelp(output);
                return 0;

            default:
                error.WriteLine($"Unknown command: {string.Join(' ', args)}");
                PrintHelp(error);
                return 2;
        }
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: dotnet run --project src/Jarvis.Host -- <command>");
        writer.WriteLine();
        writer.WriteLine("Commands:");
        writer.WriteLine("  status    Show this machine's real system status (read-only)");
        writer.WriteLine("  chat      Talk to JARVIS in natural language (needs OPENROUTER_API_KEY)");
        writer.WriteLine("  telegram  Talk to JARVIS from your Telegram account (needs JARVIS_TELEGRAM_BOT_TOKEN and JARVIS_TELEGRAM_ALLOWED_USER_ID)");
        writer.WriteLine("  tasks     Show stored Tasks and which ones are still open (read-only)");
    }
}
