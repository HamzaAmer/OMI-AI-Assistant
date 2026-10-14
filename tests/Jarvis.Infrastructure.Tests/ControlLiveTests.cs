using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.Control;

namespace Jarvis.Infrastructure.Tests;

/// <summary>A test that only runs when the owner asks for live validation (JARVIS_LIVE=1): it touches the real machine, read-only or on example.org.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("JARVIS_LIVE") != "1")
        {
            Skip = "Live validation: set JARVIS_LIVE=1 to run against the real machine.";
        }
    }
}

public class ControlLiveValidation
{
    private static readonly string Report = Path.Combine(Path.GetTempPath(), "jarvis-control-live-report.txt");

    private static void Note(string line) => File.AppendAllText(Report, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");

    private static async Task<(ToolResult Result, long Ms)> Timed(Func<Task<ToolResult>> run)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await run();
        return (result, clock.ElapsedMilliseconds);
    }

    private static Task<ToolResult> Read(ControlRig rig, string tool, object? args = null)
    {
        var valid = Assert.IsType<ToolValidation.Valid>(rig.H.Registry.Validate(new ToolCall("1", tool, JsonSerializer.Serialize(args ?? new { }))));
        return valid.Tool.Execute(valid.Arguments, CancellationToken.None);
    }

    private static string Field(string json, params string[] path)
    {
        using var document = JsonDocument.Parse(json);
        var node = document.RootElement;
        foreach (var part in path)
        {
            node = node.GetProperty(part);
        }

        return node.ToString();
    }

    private static string Clip(string text) => text.Length > 260 ? text[..260] + "..." : text;

    [LiveFact]
    public async Task Browser_open_read_second_tab_switch_and_close_on_example_org()
    {
        Environment.SetEnvironmentVariable(ControlBackends.HeadlessVariable, "1");
        using var rig = new ControlRig(live: true);
        try
        {
            var open = await Timed(() => rig.Run(ControlTools.BrowserDo, new { action = "open", url = "https://example.org" }));
            Note($"browser open example.org: {open.Ms} ms success={open.Result.Success} {Clip(open.Result.Content)}");
            Assert.True(open.Result.Success, open.Result.Content);
            var tab = Field(open.Result.Content, "data", "tab");

            var text = await Timed(() => Read(rig, ControlTools.BrowserPage, new { tab }));
            Note($"browser read text: {text.Ms} ms");
            Assert.Contains("Example Domain", text.Result.Content);

            var inspect = await Timed(() => Read(rig, ControlTools.BrowserPage, new { tab, view = "inspect" }));
            Note($"browser inspect: {inspect.Ms} ms {Clip(inspect.Result.Content)}");
            Assert.Contains("link", inspect.Result.Content);

            var second = await Timed(() => rig.Run(ControlTools.BrowserDo, new { action = "new_tab", url = "https://example.com" }));
            Note($"browser second tab: {second.Ms} ms");
            Assert.True(second.Result.Success, second.Result.Content);
            var secondTab = Field(second.Result.Content, "data", "tab");

            var tabs = await Timed(() => Read(rig, ControlTools.BrowserTabs));
            Note($"browser tabs: {tabs.Ms} ms {Clip(tabs.Result.Content)}");
            Assert.Equal("2", Field(tabs.Result.Content, "count"));

            var switched = await Timed(() => rig.Run(ControlTools.BrowserDo, new { action = "switch_tab", tab }));
            Note($"browser switch tab: {switched.Ms} ms");
            Assert.True(switched.Result.Success, switched.Result.Content);

            var shot = await rig.Run(ControlTools.BrowserDo, new { action = "screenshot", tab });
            Note($"browser screenshot: success={shot.Success}");
            Assert.True(shot.Success, shot.Content);

            var closed = await Timed(() => rig.Run(ControlTools.BrowserDo, new { action = "close_tab", tab = secondTab }));
            Note($"browser close tab: {closed.Ms} ms");
            Assert.True(closed.Result.Success, closed.Result.Content);

            var after = await Read(rig, ControlTools.BrowserTabs);
            Assert.Equal("1", Field(after.Content, "count"));
        }
        finally
        {
            await rig.Run(ControlTools.BrowserDo, new { action = "close_browser" });
        }
    }

    /// <summary>A tiny local web site (loopback only) with a download link, a sign-in style form and a file input.</summary>
    private sealed class LocalSite : IDisposable
    {
        private readonly System.Net.HttpListener _listener = new();
        private readonly Task _loop;
        public int Submissions;
        public string Address { get; }

        public LocalSite()
        {
            var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            port.Start();
            var number = ((System.Net.IPEndPoint)port.LocalEndpoint).Port;
            port.Stop();
            Address = $"http://127.0.0.1:{number}/";
            _listener.Prefixes.Add(Address);
            _listener.Start();
            _loop = Task.Run(Serve);
        }

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                System.Net.HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception failure) when (failure is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                var response = context.Response;
                byte[] body;
                switch (context.Request.Url!.AbsolutePath)
                {
                    case "/file":
                        response.ContentType = "application/octet-stream";
                        response.AddHeader("Content-Disposition", "attachment; filename=\"report.txt\"");
                        body = System.Text.Encoding.UTF8.GetBytes("hello from jarvis");
                        break;
                    case "/submit":
                        Interlocked.Increment(ref Submissions);
                        body = System.Text.Encoding.UTF8.GetBytes("<html><body>submitted</body></html>");
                        response.ContentType = "text/html";
                        break;
                    default:
                        response.ContentType = "text/html; charset=utf-8";
                        body = System.Text.Encoding.UTF8.GetBytes(
                            "<html><head><title>JARVIS test page</title></head><body><h1>JARVIS test page</h1>" +
                            "<a id=dl href=\"/file\">Download report</a>" +
                            "<form action=\"/submit\" method=\"post\"><input name=note type=text aria-label=\"Note\">" +
                            "<input name=pw type=password aria-label=\"Password\"><button type=submit>Continue</button></form>" +
                            "<input type=file aria-label=\"Attach\" onchange=\"document.getElementById('o').textContent=this.files[0].name\"><div id=o></div>" +
                            "</body></html>");
                        break;
                }

                response.ContentLength64 = body.Length;
                await response.OutputStream.WriteAsync(body);
                response.Close();
            }
        }

        public void Dispose()
        {
            _listener.Close();
            try
            {
                _loop.Wait(1_000);
            }
            catch (AggregateException)
            {
            }
        }
    }

    private static string ElementId(string inspectJson, string name)
    {
        using var document = JsonDocument.Parse(inspectJson);
        return document.RootElement.GetProperty("elements").EnumerateArray()
            .First(e => string.Equals(e.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase)).GetProperty("id").GetString()!;
    }

    [LiveFact]
    public async Task A_download_link_is_tracked_completed_renamed_and_never_run_and_a_sign_in_form_is_guarded()
    {
        Environment.SetEnvironmentVariable(ControlBackends.HeadlessVariable, "1");
        using var site = new LocalSite();
        using var rig = new ControlRig(live: true);
        try
        {
            var open = await rig.Run(ControlTools.BrowserDo, new { action = "open", url = site.Address });
            Assert.True(open.Success, open.Content);
            var tab = Field(open.Content, "data", "tab");
            var page = await Read(rig, ControlTools.BrowserPage, new { tab, view = "inspect" });
            Note($"local site inspect: {Clip(page.Content)}");

            // The download link is an ordinary click; the file lands in the JARVIS download folder and is tracked.
            var click = await rig.Run(ControlTools.BrowserDo, new { action = "click", tab, element = ElementId(page.Content, "Download report") });
            Note($"click download link: success={click.Success} {Clip(click.Content)}");
            Assert.True(click.Success, click.Content);
            string state = string.Empty;
            for (var i = 0; i < 40 && state != "completed"; i++)
            {
                await Task.Delay(250);
                var downloads = await Read(rig, ControlTools.DownloadsStatus);
                using var document = JsonDocument.Parse(downloads.Content);
                state = document.RootElement.GetProperty("downloads").EnumerateArray().FirstOrDefault().ValueKind == JsonValueKind.Object
                    ? document.RootElement.GetProperty("downloads")[0].GetProperty("state").GetString()!
                    : string.Empty;
            }

            Assert.Equal("completed", state);
            var saved = Path.Combine(rig.Suite.DownloadDirectory, "report.txt");
            Assert.Equal("hello from jarvis", File.ReadAllText(saved));
            var status = await Read(rig, ControlTools.DownloadsStatus);
            var id = JsonDocument.Parse(status.Content).RootElement.GetProperty("downloads")[0].GetProperty("id").GetString()!;
            var renamed = await rig.Run(ControlTools.DownloadManage, new { action = "rename", id, name = "final report.txt" });
            Note($"rename download: success={renamed.Success} {Clip(renamed.Content)}");
            Assert.True(renamed.Success, renamed.Content);
            Assert.True(File.Exists(Path.Combine(rig.Suite.DownloadDirectory, "final report.txt")));

            // A submit button in a form with a password field needs the owner; refused here (no approval), and nothing was posted.
            var denied = await rig.Ask(approve: false, ControlTools.BrowserDo, new { action = "click", tab, element = ElementId(page.Content, "Continue") });
            Note($"click Continue (denied): {Clip(denied)}");
            Assert.Equal(0, site.Submissions);

            // A password field is never typed into; an ordinary field is.
            var refused = await rig.Run(ControlTools.BrowserDo, new { action = "fill", tab, element = ElementId(page.Content, "Password"), text = "hunter2" });
            var note = await rig.Run(ControlTools.BrowserDo, new { action = "fill", tab, element = ElementId(page.Content, "Note"), text = "hello" });
            Note($"fill password: success={refused.Success}; fill note: success={note.Success}");
            Assert.False(refused.Success);
            Assert.True(note.Success, note.Content);
            Assert.DoesNotContain(rig.H.AuditLines.Concat(rig.H.EventLines), l => l.Contains("hunter2"));

            // A file JARVIS produced (the download) is uploaded without a tap; the page shows the name it received.
            var attach = ElementId(page.Content, "Attach");
            var upload = await rig.Run(ControlTools.BrowserDo, new { action = "upload", tab, element = attach, file = Path.Combine(rig.Suite.DownloadDirectory, "final report.txt") });
            Note($"upload own file: success={upload.Success} {Clip(upload.Content)}");
            Assert.True(upload.Success, upload.Content);
            var after = await Read(rig, ControlTools.BrowserPage, new { tab });
            Assert.Contains("final report.txt", after.Content);
        }
        finally
        {
            await rig.Run(ControlTools.BrowserDo, new { action = "close_browser" });
        }
    }

    [LiveFact]
    public async Task Software_search_is_read_only()
    {
        using var rig = new ControlRig(live: true);

        var search = await Timed(() => Read(rig, ControlTools.SoftwareSearch, new { query = "7zip" }));
        Note($"winget search 7zip: {search.Ms} ms success={search.Result.Success} {Clip(search.Result.Content)}");

        Assert.True(search.Result.Success, search.Result.Content);
        Assert.Contains("7zip", search.Result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [LiveFact]
    public async Task Media_audio_display_and_network_reads_work_on_this_machine()
    {
        using var rig = new ControlRig(live: true);
        foreach (var (tool, args) in new (string, object)[]
        {
            (ControlTools.MediaStatus, new { }),
            (ControlTools.AudioDevices, new { }),
            (ControlTools.DisplayStatus, new { }),
            (ControlTools.NetworkStatus, new { }),
            (ControlTools.NetworkTest, new { kind = "dns", target = "example.org" }),
            (ControlTools.NetworkTest, new { kind = "ping", target = "127.0.0.1" }),
            (ControlTools.NetworkTest, new { kind = "reach", target = "https://example.org" }),
            (ControlTools.DownloadsStatus, new { }),
            (ControlTools.BrowserTabs, new { }),
        })
        {
            var read = await Timed(() => Read(rig, tool, args));
            Note($"{tool}: {read.Ms} ms success={read.Result.Success} {Clip(read.Result.Content)}");
            Assert.True(read.Result.Success, tool + ": " + read.Result.Content);
        }
    }

    [LiveFact]
    public async Task Input_fallback_types_into_calculator_only_while_it_is_in_front()
    {
        var desktop = Jarvis.Infrastructure.Desktop.DesktopControl.Default;
        var suite = new ControlSuite(Jarvis.Infrastructure.Computer.ComputerControl.Default, desktop);
        var input = new InputBackend(suite);
        var before = desktop.Windows().Select(w => w.Id).ToHashSet();
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("calc.exe") { UseShellExecute = true });
        Jarvis.Infrastructure.Desktop.WindowInfo? window = null;
        for (var i = 0; i < 40 && window is null; i++)
        {
            await Task.Delay(250);
            // The Calculator is localized and hosted in ApplicationFrameHost: the new window it opened is the one.
            window = desktop.Windows().FirstOrDefault(w => !before.Contains(w.Id)
                && (w.ProcessName.Contains("Calculator", StringComparison.OrdinalIgnoreCase) || w.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)
                    || w.Title.Contains("Calculator", StringComparison.OrdinalIgnoreCase)));
        }

        Note("windows after launch: " + string.Join(" | ", desktop.Windows().Select(w => $"{w.ProcessName}/{w.Application}/{w.Title}")));
        Assert.NotNull(window);
        try
        {
            var type = ControlAction.Create("input.type", window!.Id, suite.Refs.Hold("7*6"))!;
            Note($"input.type classification: {suite.Classify(type).Risk} ({window.Application})");
            Assert.Equal(ControlRisk.ApprovalRequired, suite.Classify(type).Risk);

            // Not in front: nothing is sent.
            var other = desktop.Windows().FirstOrDefault(w => w.Id != window.Id && w.Active);
            if (other is not null)
            {
                desktop.Focus(other.Id);
                await Task.Delay(400);
                var refused = await input.ExecuteAsync(type, CancellationToken.None);
                Note($"input.type while not in front: success={refused.Success} {refused.Message}");
                Assert.False(refused.Success);
            }

            desktop.Focus(window.Id);
            await Task.Delay(600);
            var typed = await input.ExecuteAsync(type, CancellationToken.None);
            Note($"input.type 7*6 in Calculator: success={typed.Success} {typed.Message}");
            var enter = await input.ExecuteAsync(ControlAction.Create("input.key", window.Id, "Enter")!, CancellationToken.None);
            Note($"input.key Enter: success={enter.Success} {enter.Message}");
            Assert.True(typed.Success, typed.Message);
            Assert.True(enter.Success, enter.Message);
        }
        finally
        {
            desktop.Close(window!.Id);
        }
    }
}
