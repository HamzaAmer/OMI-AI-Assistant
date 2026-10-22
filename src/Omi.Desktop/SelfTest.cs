using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Omi.Shell;

namespace Omi.Desktop;

/// <summary>
/// Developer validation only (a hidden command-line switch): submits the lines of a script file through the same composer path the
/// owner uses, answers approval cards through their buttons, and writes a sanitized result file and a window snapshot. It is not part
/// of the owner experience and has no extra authority.
/// </summary>
public sealed class SelfTest
{
    private readonly string _script;
    private readonly string _report;
    private readonly string? _snapshot;

    private SelfTest(string script, string report, string? snapshot)
    {
        _script = script;
        _report = report;
        _snapshot = snapshot;
    }

    public static SelfTest? FromArguments(string[] args)
    {
        string? Value(string name)
        {
            var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        var script = Value("--selftest");
        var report = Value("--report");
        return script is not null && report is not null ? new SelfTest(script, report, Value("--snapshot")) : null;
    }

    public async Task RunAsync(MainViewModel model, Window window, Dispatcher ui)
    {
        var log = new StringBuilder();
        var started = new System.Collections.Generic.List<CommandViewModel>();
        var elapsed = new System.Collections.Concurrent.ConcurrentDictionary<CommandViewModel, long>();
        await Task.Delay(1500);

        // Lines: "CMD <text>", "DENY <text>" / "APPROVE <text>" (answer the first approval card), "WAIT <seconds>", "TYPE <text>" (typed text must not approve).
        foreach (var line in File.ReadAllLines(_script).Where(l => l.Trim().Length > 0 && !l.StartsWith('#')))
        {
            var split = line.IndexOf(' ');
            var verb = split < 0 ? line : line[..split];
            File.AppendAllText(_report + ".progress", $"{DateTime.Now:HH:mm:ss.fff} step: {line.Split(' ')[0]}{Environment.NewLine}");
            var rest = split < 0 ? string.Empty : line[(split + 1)..].Trim();
            switch (verb.ToUpperInvariant())
            {
                case "WAIT":
                    await Task.Delay(TimeSpan.FromSeconds(double.Parse(rest, System.Globalization.CultureInfo.InvariantCulture)));
                    break;
                case "MODULE":
                    // Opens a page (Home, Agents, System, Settings...) so the snapshot shows it. Navigation only.
                    await ui.InvokeAsync(() => model.Center.SelectCommand.Execute(rest));
                    break;
#if DEBUG
                case "STATE":
                    // A debug build only: step the Core through its states so every one of them can be reviewed.
                    if (_snapshot is not null)
                    {
                        var preview = Enum.TryParse<CoreVisualState>(rest, ignoreCase: true, out var parsed) ? parsed : CoreVisualState.Idle;
                        await ui.InvokeAsync(() => model.Center.PreviewState = preview);
                        await Task.Delay(500);
                        await ui.InvokeAsync(() => window.UpdateLayout());
                        await ui.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        await Task.Delay(500);
                        await ui.InvokeAsync(() => Render(window, _snapshot + "." + preview + ".png"));
                    }

                    break;
#endif
                case "CMD":
                case "DENY":
                case "APPROVE":
                case "TYPE":
                    var command = await ui.InvokeAsync(() =>
                    {
                        model.Composer.Text = rest.Replace("\\n", "\n");
                        return model.Composer.Send();
                    });
                    if (command is not null)
                    {
                        started.Add(command);
                        // Wall clock from submit to a finished phase, sampled every few milliseconds on the UI thread.
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        _ = Task.Run(async () =>
                        {
                            while (await ui.InvokeAsync(() => command.IsRunning))
                            {
                                await Task.Delay(5);
                            }

                            elapsed[command] = clock.ElapsedMilliseconds;
                        });
                    }

                    if (verb is "DENY" or "APPROVE" && command is not null)
                    {
                        File.AppendAllText(_report + ".progress", $"{DateTime.Now:HH:mm:ss.fff} answering{Environment.NewLine}");
                        await Answer(command, approve: verb == "APPROVE", ui, log, window, _snapshot);
                    }

                    break;
            }
        }

        // Wait for every command to settle.
        var deadline = DateTime.UtcNow.AddSeconds(150);
        while (DateTime.UtcNow < deadline && await ui.InvokeAsync(() => started.Any(c => c.IsRunning && !c.Approvals.Any(a => a.IsPending))))
        {
            await Task.Delay(500);
        }

        await Task.Delay(800);
        await ui.InvokeAsync(() =>
        {
            foreach (var c in started)
            {
                log.AppendLine($"[{c.Phase}] ({(elapsed.TryGetValue(c, out var ms) ? ms + " ms" : "unfinished")}) \"{Clip(c.OwnerText)}\" -> {Clip(c.Reply)}");
                log.AppendLine($"    approvals: {string.Join(", ", c.Approvals.Select(a => a.State))}; files: {c.Files.Count}; screenshot: {(c.ScreenshotPath is null ? "no" : "yes")}");
            }

            log.AppendLine($"orb: {model.Core.Orb}; ai: {model.Core.Ai}; telegram: {model.Core.Telegram}; tasks: {model.Core.Tasks.Count}; activity: {model.Core.Activity.Count}; apps: {model.Core.Apps.Count}");
            var snapshot = model.Core.Status.Snapshot;
            log.AppendLine($"status: cpu={snapshot.CpuText} ram={snapshot.RamLabel} storage={snapshot.StorageText} battery={snapshot.BatteryText} wifi={snapshot.WifiText} bt={snapshot.BluetoothText} vol={snapshot.VolumeText} bright={snapshot.BrightnessText}");
        });
        File.WriteAllText(_report, log.ToString());

        if (_snapshot is not null)
        {
            // Let the layout and item generation finish before the picture is taken.
            await ui.InvokeAsync(() => window.UpdateLayout());
            await ui.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(600);
            await ui.InvokeAsync(() => Render(window, _snapshot));
        }
    }

    private static async Task Answer(CommandViewModel command, bool approve, Dispatcher ui, StringBuilder log, Window window, string? snapshot)
    {
        for (var i = 0; i < 400; i++)
        {
            var card = await ui.InvokeAsync(() => command.Approvals.FirstOrDefault(a => a.IsPending));
            if (card is not null)
            {
                await Task.Delay(1200);
                if (snapshot is not null)
                {
                    // The approval card as the owner sees it, before it is answered.
                    await ui.InvokeAsync(() => window.UpdateLayout());
                    await ui.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    await Task.Delay(400);
                    await ui.InvokeAsync(() => Render(window, snapshot + (approve ? ".approve.png" : ".deny.png")));
                }

                await ui.InvokeAsync(() =>
                {
                    var button = approve ? card.ApproveCommand : card.DenyCommand;
                    button.Execute(null);
                });
                log.AppendLine($"card answered: {(approve ? "approve" : "deny")} -> {card.State}");
                return;
            }

            if (await ui.InvokeAsync(() => command.IsFinished))
            {
                log.AppendLine("no approval card appeared");
                return;
            }

            await Task.Delay(250);
        }
    }

    private static string Clip(string? text) =>
        string.IsNullOrEmpty(text) ? "(none)" : (text.Length > 160 ? text[..160] + "…" : text).Replace('\n', ' ');

    private static void Render(Window window, string path)
    {
        var width = (int)Math.Max(1, window.ActualWidth);
        var height = (int)Math.Max(1, window.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
