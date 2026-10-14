using System.Text.RegularExpressions;

namespace Jarvis.Infrastructure.Control;

/// <summary>
/// Software management through the Windows Package Manager (winget) and nothing else. Every call is a fixed argument template with a
/// validated package id from the winget source; there is no installer path, no MSI or EXE, no PowerShell, no downloaded script. System,
/// security, driver and runtime components are refused here again (the classifier already refused them).
/// </summary>
public sealed partial class SoftwareBackend(IControlProcessRunner runner, string executable = "winget") : IControlBackend
{
    private static readonly string[] Quiet = ["--accept-source-agreements", "--disable-interactivity"];

    public ControlDomain Domain => ControlDomain.Software;

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} ._+\-]{0,59}$")]
    private static partial Regex QueryPattern();

    public async Task<ControlRead> ReadAsync(string view, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        string[] command;
        switch (view)
        {
            case "search":
                if (!ValidQuery(args.ElementAtOrDefault(0)))
                {
                    return ControlRead.Fail("Give a plain package name to search for.");
                }

                command = ["search", args[0], "--source", "winget", "--count", "12", .. Quiet];
                break;
            case "list":
                command = args.ElementAtOrDefault(0) is { Length: > 0 } filter
                    ? ValidQuery(filter) ? ["list", "--query", filter, .. Quiet] : []
                    : ["list", .. Quiet];
                if (command.Length == 0)
                {
                    return ControlRead.Fail("Give a plain package name to filter by.");
                }

                break;
            case "upgradable":
                command = ["upgrade", .. Quiet];
                break;
            case "info":
                if (ControlPolicy.IsValidPackageId(args.ElementAtOrDefault(0)) && args[0].Contains('.'))
                {
                    command = ["show", "--id", args[0], "--exact", "--source", "winget", .. Quiet];
                }
                else if (ValidQuery(args.ElementAtOrDefault(0)))
                {
                    // A product name ("VLC", "Visual Studio Code"): winget picks the one package it matches.
                    command = ["show", "--query", args[0], "--source", "winget", .. Quiet];
                }
                else
                {
                    return ControlRead.Fail("That is not a valid package id.");
                }

                break;
            default:
                return ControlRead.Fail("Unknown software view.");
        }

        ProcessOutput output;
        try
        {
            output = await runner.RunAsync(executable, command, TimeSpan.FromSeconds(60), cancellationToken);
        }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ControlRead.Fail("The Windows Package Manager (winget) isn't available on this PC.");
        }

        if (output.TimedOut)
        {
            return ControlRead.Fail("winget took too long to answer.");
        }

        return view == "info" ? Info(output.Output) : Table(view, output.Output, output.ExitCode);
    }

    private static bool ValidQuery(string? query) => query is not null && !query.StartsWith('-') && QueryPattern().IsMatch(query);

    private static ControlRead Info(string output)
    {
        string? Field(string name) => output.Split('\n').Select(l => l.Trim())
            .Where(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)).Select(l => l[(name.Length + 1)..].Trim()).FirstOrDefault();

        var version = Field("Version");
        if (version is null)
        {
            return ControlRead.Fail("No such package.");
        }

        var description = Field("Description") ?? Field("Description ") ?? string.Empty;
        return ControlRead.Ok(new
        {
            version,
            publisher = Field("Publisher"),
            homepage = Field("Homepage"),
            license = Field("License"),
            description = description.Length > 240 ? description[..240] + "…" : description,
        });
    }

    /// <summary>Reads winget's column table by the header's column positions. Spinner lines and notices are skipped.</summary>
    internal static ControlRead Table(string view, string output, int exitCode)
    {
        var lines = output.Replace("\r", string.Empty).Split('\n').ToList();
        var separator = lines.FindIndex(l => l.Length > 8 && l.Trim().All(c => c == '-'));
        if (separator < 1)
        {
            // "No installed package found matching input criteria." and similar: an honest empty answer, not a failure.
            return exitCode == 0 || output.Contains("No ", StringComparison.OrdinalIgnoreCase) || output.Contains("found matching", StringComparison.OrdinalIgnoreCase)
                ? ControlRead.Ok(new { count = 0, packages = Array.Empty<object>() })
                : ControlRead.Fail("winget could not answer that.");
        }

        var header = lines[separator - 1];
        var idStart = header.IndexOf("Id", StringComparison.Ordinal);
        var versionStart = header.IndexOf("Version", StringComparison.Ordinal);
        if (idStart < 0 || versionStart < 0)
        {
            return ControlRead.Fail("winget answered in a format I could not read.");
        }

        var availableStart = header.IndexOf("Available", StringComparison.Ordinal);
        var packages = new List<object>();
        foreach (var line in lines.Skip(separator + 1))
        {
            if (line.Length <= versionStart || line.Trim().Length == 0 || line.Contains("upgrades available", StringComparison.OrdinalIgnoreCase))
            {
                if (line.Contains("upgrades available", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                continue;
            }

            string Cut(int from, int to) => from >= line.Length ? string.Empty : line[from..Math.Min(to < 0 ? line.Length : to, line.Length)].Trim();
            var name = Cut(0, idStart);
            var id = Cut(idStart, versionStart);
            // The version ends where the next column (Available, Match or Source) begins.
            var nextColumn = new[] { availableStart, header.IndexOf("Match", StringComparison.Ordinal), header.IndexOf("Source", StringComparison.Ordinal) }
                .Where(c => c > versionStart).DefaultIfEmpty(-1).Min();
            var version = Cut(versionStart, nextColumn);
            if (id.Length == 0 || id.Contains(' '))
            {
                continue;
            }

            packages.Add(new { name, id, version, available = view == "upgradable" && availableStart > 0 ? Cut(availableStart, -1).Split(' ')[0] : null });
            if (packages.Count >= 40)
            {
                break;
            }
        }

        return ControlRead.Ok(new { count = packages.Count, packages });
    }

    public async Task<ControlResult> ExecuteAsync(ControlAction action, CancellationToken cancellationToken)
    {
        var id = action.Argument(0);
        if (action.Domain != ControlDomain.Software || !ControlPolicy.IsValidPackageId(id) || ControlPolicy.ProtectedPackageReason(id) is not null)
        {
            return ControlResult.Fail("That package can't be changed by JARVIS.");
        }

        string[] command = action.Operation switch
        {
            "install" => ["install", "--id", id, "--exact", "--source", "winget", "--silent", "--accept-package-agreements", .. Quiet],
            "update" => ["upgrade", "--id", id, "--exact", "--source", "winget", "--silent", "--accept-package-agreements", .. Quiet],
            "uninstall" => ["uninstall", "--id", id, "--exact", "--silent", .. Quiet],
            _ => [],
        };
        if (command.Length == 0)
        {
            return ControlResult.Fail("Unsupported software action.");
        }

        ProcessOutput output;
        try
        {
            output = await runner.RunAsync(executable, command, TimeSpan.FromMinutes(12), cancellationToken);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The program could not even start: nothing happened.
            return ControlResult.Fail("The Windows Package Manager (winget) isn't available on this PC.");
        }

        if (output.TimedOut)
        {
            return ControlResult.Maybe("The package manager did not finish in time; the change may or may not have happened.");
        }

        if (output.ExitCode == 0)
        {
            return ControlResult.Ok(action.Describe.TrimEnd('?') + " finished.");
        }

        var lowered = output.Output.ToLowerInvariant();
        if (lowered.Contains("no installed package") || lowered.Contains("no available upgrade") || lowered.Contains("no applicable upgrade"))
        {
            return ControlResult.Fail("There is nothing to do for that package (not installed, or already up to date).");
        }

        if (lowered.Contains("no package found"))
        {
            return ControlResult.Fail("winget has no package with that id.");
        }

        return ControlResult.Fail("The package manager reported an error and nothing is known to have changed.");
    }
}
