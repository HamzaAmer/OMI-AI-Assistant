namespace Jarvis.Infrastructure.Apps;

/// <summary>
/// Discovers launchable user applications the way the Start menu lists them, never by scanning disks for executables:
/// the shell's Applications folder (desktop apps, Microsoft Store/MSIX apps and Start menu entries together) and, for process hints and
/// elevation flags, the Start Menu shortcuts of the current user and of all users. If the shell folder is unavailable the shortcuts
/// alone provide the list. Read-only; nothing is launched here. The launch target it records is
/// <c>shell:AppsFolder\&lt;AppID&gt;</c> (or the shortcut file), which only the trusted catalog entry can supply.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsApplicationSource : IApplicationSource
{
    private sealed record ShortcutInfo(string Path, string? Target, bool Elevated);

    public IReadOnlyList<RawApp> Discover()
    {
        var shortcuts = ReadStartMenuShortcuts();
        var apps = new List<RawApp>();

        foreach (var (name, appId) in ReadAppsFolder())
        {
            if (!IsLaunchableAppId(appId, out var exeFromId))
            {
                continue;
            }

            var key = ApplicationCatalog.Normalize(name);
            shortcuts.TryGetValue(key, out var shortcut);
            apps.Add(new RawApp(
                name,
                @"shell:AppsFolder\" + appId,
                "Start apps",
                null,
                Hints(name, appId, exeFromId, shortcut?.Target),
                shortcut?.Elevated ?? false));
        }

        if (apps.Count == 0)
        {
            // The shell folder gave nothing: the Start Menu shortcuts alone are still a usable catalog.
            foreach (var shortcut in shortcuts.Values)
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(shortcut.Path);
                apps.Add(new RawApp(name, shortcut.Path, "Start menu", null, Hints(name, string.Empty, null, shortcut.Target), shortcut.Elevated));
            }
        }

        return apps;
    }

    private static List<string> Hints(string name, string appId, string? exeFromId, string? shortcutTarget)
    {
        var hints = new List<string>();
        if (exeFromId is not null)
        {
            hints.Add(exeFromId);
        }

        if (shortcutTarget is not null && shortcutTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            hints.Add(System.IO.Path.GetFileNameWithoutExtension(shortcutTarget));
        }

        // A process is very often named like the application: "Spotify" runs as Spotify, "Discord" as Discord.
        var compact = new string(name.Where(char.IsAsciiLetterOrDigit).ToArray());
        if (compact.Length >= 3)
        {
            hints.Add(compact);
        }

        var lastSegment = appId.Split('.', '!').LastOrDefault();
        if (lastSegment is { Length: >= 4 } && lastSegment.All(char.IsAsciiLetterOrDigit))
        {
            hints.Add(lastSegment);
        }

        return hints;
    }

    /// <summary>Package and shortcut ids (no path separators) are launchable; a path must be an executable, never a document or a link.</summary>
    private static bool IsLaunchableAppId(string appId, out string? executableName)
    {
        executableName = null;
        if (string.IsNullOrWhiteSpace(appId))
        {
            return false;
        }

        if (appId.Contains('\\') || appId.Contains('/') || appId.Contains(':'))
        {
            if (!appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            executableName = System.IO.Path.GetFileNameWithoutExtension(appId);
        }

        return true;
    }

    private static List<(string Name, string AppId)> ReadAppsFolder()
    {
        var results = new List<(string, string)>();
        object? shell = null;
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type is null)
            {
                return results;
            }

            shell = Activator.CreateInstance(type);
            dynamic folder = ((dynamic)shell!).NameSpace("shell:AppsFolder");
            if (folder is null)
            {
                return results;
            }

            foreach (dynamic item in folder.Items())
            {
                string name = item.Name;
                string path = item.Path;
                results.Add((name, path));
            }
        }
        catch (Exception)
        {
            // Any shell failure just means this source reports nothing.
        }
        finally
        {
            if (shell is not null && System.Runtime.InteropServices.Marshal.IsComObject(shell))
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
            }
        }

        return results;
    }

    private static Dictionary<string, ShortcutInfo> ReadStartMenuShortcuts()
    {
        var found = new Dictionary<string, ShortcutInfo>(StringComparer.Ordinal);
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
        };

        object? scriptShell = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            scriptShell = type is null ? null : Activator.CreateInstance(type);
        }
        catch (Exception)
        {
            scriptShell = null;
        }

        try
        {
            foreach (var root in roots.Where(r => !string.IsNullOrEmpty(r) && Directory.Exists(System.IO.Path.Combine(r, "Programs"))))
            {
                List<string> files;
                try
                {
                    files = Directory.EnumerateFiles(System.IO.Path.Combine(root, "Programs"), "*.lnk", SearchOption.AllDirectories).ToList();
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var file in files)
                {
                    var key = ApplicationCatalog.Normalize(System.IO.Path.GetFileNameWithoutExtension(file));
                    if (key.Length == 0 || found.ContainsKey(key))
                    {
                        continue;
                    }

                    string? target = null;
                    try
                    {
                        if (scriptShell is not null)
                        {
                            dynamic link = ((dynamic)scriptShell).CreateShortcut(file);
                            string resolved = link.TargetPath;
                            target = string.IsNullOrWhiteSpace(resolved) ? null : resolved;
                        }
                    }
                    catch (Exception)
                    {
                        target = null;
                    }

                    found[key] = new ShortcutInfo(file, target, RunsAsAdministrator(file));
                }
            }
        }
        finally
        {
            if (scriptShell is not null && System.Runtime.InteropServices.Marshal.IsComObject(scriptShell))
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(scriptShell);
            }
        }

        return found;
    }

    /// <summary>The shell-link header's "run as administrator" flag. Such shortcuts are never launched by JARVIS.</summary>
    private static bool RunsAsAdministrator(string shortcutPath)
    {
        try
        {
            using var stream = File.OpenRead(shortcutPath);
            var header = new byte[0x18];
            if (stream.Read(header, 0, header.Length) < header.Length)
            {
                return false;
            }

            var flags = BitConverter.ToUInt32(header, 0x14);
            return (flags & 0x2000) != 0;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// A few built-in Windows desktop programs that the Start apps list does not always include, but that are clearly user applications:
/// Notepad, Calculator, Paint and File Explorer. Each is listed only if its executable exists in the Windows directory. This is
/// a fixed, tiny list of trusted paths, not a scan.
/// </summary>
public sealed class WellKnownWindowsAppsSource : IApplicationSource
{
    public IReadOnlyList<RawApp> Discover()
    {
        var system = Environment.SystemDirectory;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        (string Name, string Path, string[] Hints)[] known =
        [
            ("Notepad", System.IO.Path.Combine(system, "notepad.exe"), ["notepad"]),
            ("Calculator", System.IO.Path.Combine(system, "calc.exe"), ["CalculatorApp", "calc", "Calculator"]),
            ("Paint", System.IO.Path.Combine(system, "mspaint.exe"), ["mspaint", "PaintApp"]),
            ("File Explorer", System.IO.Path.Combine(windows, "explorer.exe"), ["explorer"]),
        ];
        return [.. known.Where(k => File.Exists(k.Path)).Select(k => new RawApp(k.Name, k.Path, "Windows", "Microsoft", k.Hints, false))];
    }
}
