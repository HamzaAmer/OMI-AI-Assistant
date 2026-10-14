using System.Diagnostics;

namespace Jarvis.Infrastructure.Control;

/// <summary>
/// The unified download manager over the board the browser feeds: what is active (with progress), finished, failed or cancelled; cancel
/// a JARVIS-owned transfer; rename or move a finished file; show it in its folder. Only files inside the JARVIS download folder are
/// touched, a name is always sanitized and never overwrites, and a downloaded program or script is never started from here.
/// </summary>
public sealed class DownloadBackend(ControlSuite suite, Action<string>? reveal = null) : IControlBackend
{
    private readonly Action<string> _reveal = reveal ?? RevealInExplorer;

    public ControlDomain Domain => ControlDomain.Download;

    public Task<ControlRead> ReadAsync(string view, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        if (view != "list")
        {
            return Task.FromResult(ControlRead.Fail("Unknown download view."));
        }

        var now = suite.Time.GetUtcNow();
        var items = suite.Downloads.All().Take(25).Select(d => new
        {
            id = d.Id,
            file = d.FileName,
            state = d.State.ToString().ToLowerInvariant(),
            percent = d.Total is > 0 ? (int?)Math.Min(100, (int)(d.Bytes * 100 / d.Total.Value)) : null,
            bytes = d.Bytes,
            isProgram = d.IsProgram,
            note = d.IsProgram ? "A program or script: kept as a file and never run by JARVIS." : d.Detail,
            ageSeconds = (int)(now - d.Started).TotalSeconds,
        }).ToList();
        return Task.FromResult(ControlRead.Ok(new
        {
            count = items.Count,
            active = items.Count(i => i.state == "active"),
            downloads = items,
        }));
    }

    public async Task<ControlResult> ExecuteAsync(ControlAction action, CancellationToken cancellationToken)
    {
        var entry = action.Argument(0).Length == 0 ? suite.Downloads.Latest(completedOnly: action.Operation == "reveal") : suite.Downloads.Find(action.Argument(0));
        if (entry is null)
        {
            return ControlResult.Fail("I don't know that download.");
        }

        switch (action.Operation)
        {
            case "cancel":
                if (entry.State != DownloadState.Active)
                {
                    return ControlResult.Fail("That download is not in progress.");
                }

                if (entry.Cancel is { } cancel)
                {
                    await cancel();
                }

                entry.State = DownloadState.Cancelled;
                return ControlResult.Ok($"Cancelled the download of {entry.FileName}.");

            case "rename":
                {
                    if (entry.State != DownloadState.Completed || !File.Exists(entry.Path) || !Inside(entry.Path))
                    {
                        return ControlResult.Fail("Only a finished download can be renamed.");
                    }

                    var name = DownloadBoard.SafeFileName(action.Argument(1), string.Empty);
                    if (name.Length == 0)
                    {
                        return ControlResult.Fail("That is not a usable file name.");
                    }

                    // Renaming never turns a document into a program by changing its extension.
                    if (DownloadBoard.IsProgramFile(name) && !DownloadBoard.IsProgramFile(entry.FileName))
                    {
                        return ControlResult.Fail("A downloaded file can't be renamed into a program or script.");
                    }

                    var target = suite.Downloads.UniquePath(name);
                    File.Move(entry.Path, target);
                    entry.Path = target;
                    entry.FileName = Path.GetFileName(target);
                    return ControlResult.Ok($"Renamed to {entry.FileName}.", new { file = entry.FileName });
                }

            case "move":
                {
                    var folder = suite.Refs.Held(action.Argument(1)) ?? string.Empty;
                    if (entry.State != DownloadState.Completed || !File.Exists(entry.Path) || !Inside(entry.Path))
                    {
                        return ControlResult.Fail("Only a finished download can be moved.");
                    }

                    if (suite.Computer.Policy.Evaluate(folder, Computer.PathUse.Write) != Computer.PathVerdict.Allowed || !Directory.Exists(folder))
                    {
                        return ControlResult.Fail("That folder can't receive files.");
                    }

                    var target = Path.Combine(folder, entry.FileName);
                    for (var i = 2; File.Exists(target); i++)
                    {
                        target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(entry.FileName)} ({i}){Path.GetExtension(entry.FileName)}");
                    }

                    File.Move(entry.Path, target);
                    entry.Path = target;
                    entry.FileName = Path.GetFileName(target);
                    return ControlResult.Ok($"Moved {entry.FileName}.", new { file = entry.FileName });
                }

            case "reveal":
                if (!File.Exists(entry.Path))
                {
                    return ControlResult.Fail("That file is no longer there.");
                }

                _reveal(entry.Path);
                return ControlResult.Ok($"Showing {entry.FileName} in its folder.");

            default:
                return ControlResult.Fail("Unsupported download action.");
        }
    }

    private bool Inside(string path) => Computer.PathPolicy.IsUnder(path, suite.DownloadDirectory);

    private static void RevealInExplorer(string path)
    {
        var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        info.ArgumentList.Add("/select," + path);
        Process.Start(info)?.Dispose();
    }
}
