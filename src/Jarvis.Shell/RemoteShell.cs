using Jarvis.Memory;

namespace Jarvis.Shell;

/// <summary>Builds the shell that fronts the always-on runtime: the same <see cref="ShellCore"/>, fed by a pipe instead of in-process objects.</summary>
public static class RemoteShell
{
    public static (ShellCore Core, RemoteRuntime Runtime) Create(
        IShellDispatcher ui, string pipeName, IRuntimeLauncher? launcher, Action<string>? log = null, bool autoStart = true)
    {
        var runtime = new RemoteRuntime(pipeName, autoStart ? launcher : null, log);
        var core = new ShellCore(
            runtime,
            new DirectSubmitter(),
            runtime,
            ui,
            new ShellCoreOptions
            {
                Status = runtime,
                Apps = runtime,
                ProgressSource = runtime,
                MemoryPanel = runtime,
                Schedules = runtime,
                Runs = runtime,
                AgentSource = runtime,
                VoiceControl = runtime,
                RunTool = runtime.RunQuickAsync,
            });

        // Until the runtime answers, the shell says it is offline rather than pretending.
        core.SetOnline(false);
        runtime.LinkChanged += link => core.SetOnline(link == RuntimeLink.Connected);
        runtime.TelegramChanged += status =>
            core.SetTelegram(Enum.TryParse<TelegramStatus>(status, out var parsed) ? parsed : TelegramStatus.NotConfigured);
        runtime.ProviderLine += core.NoteProviderLine;
        runtime.VoiceChanged += core.SetVoice;
        core.Start();
        runtime.Start();
        return (core, runtime);
    }
}
