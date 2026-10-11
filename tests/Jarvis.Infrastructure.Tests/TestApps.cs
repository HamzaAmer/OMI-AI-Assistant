using Jarvis.Infrastructure.Apps;

namespace Jarvis.Infrastructure.Tests;

internal sealed class FakeAppSource(params RawApp[] apps) : IApplicationSource
{
    public IReadOnlyList<RawApp> Discover() => apps;
}

/// <summary>A deterministic application catalog for tests, independent of what is installed on the machine running them.</summary>
internal static class TestApps
{
    public static string TargetOf(string name) => @"shell:AppsFolder\test." + name.Replace(' ', '_');

    public static RawApp App(string name, bool elevated = false, params string[] hints) =>
        new(name, TargetOf(name), "Test", null, hints, elevated);

    public static RawApp[] Defaults() =>
    [
        App("Notepad", false, "notepad"),
        App("Calculator", false, "CalculatorApp"),
        App("Spotify", false, "Spotify"),
        App("Discord", false, "Discord"),
        App("Google Chrome", false, "chrome"),
        App("Visual Studio Code", false, "Code"),
        App("Visual Studio Code - Insiders", false, "Code - Insiders"),
        App("Windows PowerShell", false, "powershell"),
        App("Windows Terminal", false, "wt"),
        App("Python 3.12", false, "python"),
        App("Registry Editor", false, "regedit"),
        App("Admin Tool", true, "admintool"),
        App("Uninstall Spotify", false, "Uninstall"),
        App("Spotify Help", false, "Spotify"),
    ];

    public static ApplicationCatalog Create(params RawApp[] extra) => new([new FakeAppSource([.. Defaults(), .. extra])]);

    public static readonly ApplicationCatalog Catalog = Create();

    public static string IdOf(string name) =>
        Catalog.Resolve(name) is AppResolution.Unique unique ? unique.App.Id : throw new InvalidOperationException($"test catalog has no unique '{name}'");
}
