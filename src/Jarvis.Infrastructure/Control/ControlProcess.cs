using System.Diagnostics;
using System.Text;

namespace Jarvis.Infrastructure.Control;

public sealed record ProcessOutput(int ExitCode, string Output, bool TimedOut);

/// <summary>
/// Runs one fixed program with a fixed argument list (never a shell, never a command line built from text) and returns what it printed.
/// Only the backends call it, with templates written in code; the test suite replaces it with a fake.
/// </summary>
public interface IControlProcessRunner
{
    Task<ProcessOutput> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed class SystemControlProcessRunner : IControlProcessRunner
{
    public const int MaxOutputCharacters = 64_000;

    public async Task<ProcessOutput> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = info };
        var output = new StringBuilder();
        void Collect(object _, DataReceivedEventArgs e)
        {
            if (e.Data is null)
            {
                return;
            }

            lock (output)
            {
                if (output.Length < MaxOutputCharacters)
                {
                    output.AppendLine(e.Data);
                }
            }
        }

        process.OutputDataReceived += Collect;
        process.ErrorDataReceived += Collect;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
            // The asynchronous readers finish a moment after exit.
            process.WaitForExit();
            lock (output)
            {
                return new ProcessOutput(process.ExitCode, output.ToString(), false);
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception failure) when (failure is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            lock (output)
            {
                return new ProcessOutput(-1, output.ToString(), true);
            }
        }
    }
}
