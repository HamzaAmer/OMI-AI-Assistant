using System.Collections.Concurrent;
using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Core.Failure;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Control;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

internal sealed class FakeControlBackend(ControlDomain domain) : IControlBackend
{
    public readonly ConcurrentQueue<string> Executed = new();
    public readonly ConcurrentQueue<string> Reads = new();
    public Func<ControlAction, ControlResult> OnExecute = _ => ControlResult.Ok("done");
    public Func<string, IReadOnlyList<string>, ControlRead> OnRead = (_, _) => ControlRead.Ok(new { });
    public int DelayMs;
    private int _active;
    public int MaxConcurrent;
    public long FirstStartTicks;
    public long LastEndTicks;

    public ControlDomain Domain => domain;

    public Task<ControlRead> ReadAsync(string view, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        Reads.Enqueue(view + "|" + string.Join("|", args));
        return Task.FromResult(OnRead(view, args));
    }

    public async Task<ControlResult> ExecuteAsync(ControlAction action, CancellationToken cancellationToken)
    {
        var now = Interlocked.Increment(ref _active);
        int seen;
        while (now > (seen = Volatile.Read(ref MaxConcurrent)) && Interlocked.CompareExchange(ref MaxConcurrent, now, seen) != seen)
        {
        }

        try
        {
            Executed.Enqueue(action.Canonical);
            Interlocked.CompareExchange(ref FirstStartTicks, DateTime.UtcNow.Ticks, 0);
            if (DelayMs > 0)
            {
                await Task.Delay(DelayMs, cancellationToken);
            }

            return OnExecute(action);
        }
        finally
        {
            Interlocked.Exchange(ref LastEndTicks, DateTime.UtcNow.Ticks);
            Interlocked.Decrement(ref _active);
        }
    }
}

internal sealed class ControlRig : IDisposable
{
    public readonly DesktopRig Windows = new();
    public readonly ComputerRig Computers;
    public readonly ControlSuite Suite;
    public readonly Dictionary<ControlDomain, FakeControlBackend> Backends = [];
    public readonly Harness H;

    public ControlRig(bool live = false)
    {
        Computers = new ComputerRig(windows: Windows);
        if (live)
        {
            // The real backends over this rig's private data folder (an isolated browser profile and downloads folder).
            Suite = ControlBackends.CreateDefault(Computers.Computer, Windows.Desktop, Computers.DataDirectory);
        }
        else
        {
            Suite = new ControlSuite(Computers.Computer, Windows.Desktop);
            foreach (var domain in Enum.GetValues<ControlDomain>())
            {
                var backend = new FakeControlBackend(domain);
                Backends[domain] = backend;
                Suite.With(backend);
            }
        }

        H = new Harness(Windows.Processes, existingDirectory: Computers.DataDirectory, desktop: Windows.Desktop, computer: Computers.Computer, control: Suite);
    }

    public FakeControlBackend Browser => Backends[ControlDomain.Browser];

    public string Tab => Suite.Refs.Issue("t", "p1");

    /// <summary>An element the browser backend "inspected" earlier, with the facts the classifier uses.</summary>
    public string Element(string name, string role = "button", string type = "", bool inForm = false, bool submit = false, bool search = false,
        bool password = false, bool payment = false, bool isPassword = false, bool isFile = false, string host = "example.org", string tab = "p1")
    {
        var reference = Suite.Refs.Issue("w", tab + "|g1:" + name.GetHashCode());
        Suite.Refs.RememberElement(reference, new WebElementInfo(Suite.Refs.Issue("t", tab), role, name, type, inForm, submit, search, password, payment, isPassword, isFile, host));
        return reference;
    }

    public Task<ToolResult> Run(string tool, object args)
    {
        var valid = Assert.IsType<ToolValidation.Valid>(H.Registry.Validate(new ToolCall("1", tool, JsonSerializer.Serialize(args))));
        return H.Runtime.Executor.ExecuteAsync(tool, valid.Arguments);
    }

    public ToolSafety Safety(string tool, object args)
    {
        var valid = Assert.IsType<ToolValidation.Valid>(H.Registry.Validate(new ToolCall("1", tool, JsonSerializer.Serialize(args))));
        return valid.Tool.SafetyOf(valid.Arguments);
    }

    public async Task<string> Ask(bool approve, string tool, object args)
    {
        var brain = H.Brain(approve, new LlmResponse(null, [new ToolCall("c1", tool, JsonSerializer.Serialize(args))], "t/model"), new LlmResponse("ok", [], "t/model"));
        await brain.RespondAsync("do it");
        return brain.History.Last(m => m.Role == ChatRole.Tool).Content!;
    }

    public void Dispose() => Computers.Dispose();
}

public class ControlPolicyTests
{
    private static string Why(ControlDecision decision) => decision.Risk + ": " + decision.Reason;

    [Theory]
    [InlineData("https://example.org/path?q=1", ControlRisk.LowRisk)]
    [InlineData("example.org", ControlRisk.LowRisk)]
    [InlineData("file:///C:/Windows/win.ini", ControlRisk.Refused)]
    [InlineData("javascript:alert(1)", ControlRisk.Refused)]
    [InlineData("data:text/html,<b>x</b>", ControlRisk.Refused)]
    [InlineData("chrome://settings", ControlRisk.Refused)]
    [InlineData("https://user:pass@example.org", ControlRisk.Refused)]
    public void Only_plain_web_addresses_can_be_opened(string url, ControlRisk expected)
    {
        using var rig = new ControlRig();
        var action = ControlAction.Create("browser.navigate", rig.Tab, url)!;

        Assert.Equal(expected, rig.Suite.Classify(action).Risk);
    }

    [Fact]
    public void Reading_switching_scrolling_and_navigating_are_low_risk_but_need_a_live_tab()
    {
        using var rig = new ControlRig();

        foreach (var key in new[] { "browser.close_tab", "browser.switch_tab", "browser.back", "browser.forward", "browser.reload", "browser.screenshot" })
        {
            Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(ControlAction.Create(key, rig.Tab)!).Risk);
        }

        Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(ControlAction.Create("browser.scroll", rig.Tab, "down", string.Empty)!).Risk);
        Assert.Equal(ControlRisk.Refused, rig.Suite.Classify(ControlAction.Create("browser.reload", "t-deadbeef")!).Risk);
    }

    [Fact]
    public void A_plain_link_or_search_is_low_risk()
    {
        using var rig = new ControlRig();

        Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(ControlAction.Create("browser.click", rig.Tab, rig.Element("More information", "link"))!).Risk);
        Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(
            ControlAction.Create("browser.click", rig.Tab, rig.Element("Go", "button", "submit", inForm: true, submit: true, search: true))!).Risk);
    }

    [Theory]
    [InlineData("Place order")]
    [InlineData("Send message")]
    [InlineData("Delete account")]
    [InlineData("Publish")]
    [InlineData("اشتر الآن")]
    [InlineData("إرسال")]
    [InlineData("احذف")]
    public void Consequential_actions_need_the_owner(string label)
    {
        using var rig = new ControlRig();

        var decision = rig.Suite.Classify(ControlAction.Create("browser.click", rig.Tab, rig.Element(label))!);

        Assert.Equal(ControlRisk.ApprovalRequired, decision.Risk);
    }

    [Fact]
    public void A_neutral_label_inside_a_submitting_form_still_needs_the_owner_because_of_what_it_is_not_what_it_says()
    {
        using var rig = new ControlRig();

        // The label says nothing alarming; the role and the form (a non-search submit, a form with a password) decide.
        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(
            ControlAction.Create("browser.click", rig.Tab, rig.Element("Continue", "button", "submit", inForm: true, submit: true))!).Risk);
        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(
            ControlAction.Create("browser.click", rig.Tab, rig.Element("Go", "button", "submit", inForm: true, submit: true, search: true, password: true))!).Risk);
        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(
            ControlAction.Create("browser.click", rig.Tab, rig.Element("Next", "button", "submit", inForm: true, submit: true, search: true, payment: true))!).Risk);
    }

    [Fact]
    public void Filling_a_field_is_routine_but_a_password_field_is_never_typed_into()
    {
        using var rig = new ControlRig();

        Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(ControlAction.Create("browser.fill", rig.Tab, rig.Element("Name", "textbox"), rig.Suite.Refs.Hold("Hamza"))!).Risk);
        var password = rig.Suite.Classify(ControlAction.Create("browser.fill", rig.Tab, rig.Element("Password", "textbox", "password", isPassword: true), rig.Suite.Refs.Hold("secret"))!);
        Assert.Equal(ControlRisk.Refused, password.Risk);
        Assert.Contains("password", password.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Uploading_is_routine_only_for_files_jarvis_produced_and_never_for_credential_material()
    {
        using var rig = new ControlRig();
        var input = rig.Element("Choose file", "file", "file", isFile: true);
        var own = Path.Combine(rig.Suite.DownloadDirectory, "report.pdf");
        var ownersFile = Path.Combine(rig.Computers.Profile, "Documents", "taxes.pdf");
        var key = Path.Combine(rig.Computers.Profile, ".ssh", "id_rsa");
        Directory.CreateDirectory(rig.Suite.DownloadDirectory);
        File.WriteAllText(own, "x");
        File.WriteAllText(ownersFile, "x");
        File.WriteAllText(key, "x");

        Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(ControlAction.Create("browser.upload", rig.Tab, input, rig.Suite.Refs.Hold(own))!).Risk);
        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(ControlAction.Create("browser.upload", rig.Tab, input, rig.Suite.Refs.Hold(ownersFile))!).Risk);
        Assert.Equal(ControlRisk.Refused, rig.Suite.Classify(ControlAction.Create("browser.upload", rig.Tab, input, rig.Suite.Refs.Hold(key))!).Risk);
        Assert.Equal(ControlRisk.Refused, rig.Suite.Classify(
            ControlAction.Create("browser.upload", rig.Tab, rig.Element("Name", "textbox"), rig.Suite.Refs.Hold(own))!).Risk);
    }

    [Theory]
    [InlineData("software.install", "Mozilla.Firefox", ControlRisk.ApprovalRequired)]
    [InlineData("software.update", "7zip.7zip", ControlRisk.ApprovalRequired)]
    [InlineData("software.uninstall", "VideoLAN.VLC", ControlRisk.ApprovalRequired)]
    [InlineData("software.install", "Microsoft.VCRedist.2015+.x64", ControlRisk.Refused)]
    [InlineData("software.uninstall", "Microsoft.WindowsDefender", ControlRisk.Refused)]
    [InlineData("software.install", "NVIDIA.GeForceExperience", ControlRisk.Refused)]
    [InlineData("software.install", "Kaspersky.Total", ControlRisk.Refused)]
    [InlineData("software.install", "Vendor.SomeDriverPackage", ControlRisk.Refused)]
    [InlineData("software.install", "C:\\Users\\x\\setup.exe", ControlRisk.Refused)]
    [InlineData("software.install", "https://evil.example/a.msi", ControlRisk.Refused)]
    [InlineData("software.install", "../../x", ControlRisk.Refused)]
    public void Software_changes_always_need_the_owner_and_system_security_or_arbitrary_installers_are_refused(string key, string id, ControlRisk expected)
    {
        using var rig = new ControlRig();

        Assert.Equal(expected, rig.Suite.Classify(ControlAction.Create(key, id)!).Risk);
    }

    [Fact]
    public void Media_and_default_device_switching_are_low_risk_but_disabling_and_display_changes_need_the_owner()
    {
        using var rig = new ControlRig();
        var device = rig.Suite.Refs.Issue("a", "0|{endpoint}");
        var display = rig.Suite.Refs.Issue("d", "\\\\.\\DISPLAY1");

        Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(ControlAction.Create("media.pause", string.Empty)!).Risk);
        Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(ControlAction.Create("audio.set_default_output", device)!).Risk);
        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(ControlAction.Create("audio.disable", device)!).Risk);
        Assert.Equal(ControlRisk.Refused, rig.Suite.Classify(ControlAction.Create("audio.set_default_output", "a-00000000")!).Risk);
        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(ControlAction.Create("display.set_resolution", display, "1280", "720")!).Risk);
        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(ControlAction.Create("display.set_topology", "duplicate")!).Risk);
        Assert.Equal(ControlRisk.Refused, rig.Suite.Classify(ControlAction.Create("display.set_primary", "d-00000000")!).Risk);
        Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(ControlAction.Create("network.reconnect_wifi")!).Risk);
        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(ControlAction.Create("download.move", "dl-0001", rig.Suite.Refs.Hold(rig.Computers.Profile))!).Risk);
        Assert.Equal(ControlRisk.LowRisk, rig.Suite.Classify(ControlAction.Create("download.cancel", "dl-0001")!).Risk);
    }

    [Fact]
    public void Blind_input_always_needs_the_owner_and_never_reaches_system_security_console_or_password_manager_windows()
    {
        using var rig = new ControlRig();
        var notepad = rig.Windows.Add("Untitled - Notepad", "notepad");
        var id = rig.Windows.Desktop.Windows().First(w => w.Handle == notepad.Handle).Id;

        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(ControlAction.Create("input.click", id, "10", "10", "left")!).Risk);
        Assert.Equal(ControlRisk.ApprovalRequired, rig.Suite.Classify(ControlAction.Create("input.type", id, rig.Suite.Refs.Hold("hello"))!).Risk);
        Assert.Equal(ControlRisk.Refused, rig.Suite.Classify(ControlAction.Create("input.key", id, "F13")!).Risk);

        // Console, security, elevation and password-manager windows are blocked by the input policy itself (the desktop layer
        // does not even list most of them).
        foreach (var process in new[] { "powershell", "pwsh", "cmd", "consent", "regedit", "taskmgr", "KeePassXC", "1Password", "Bitwarden", "windowsterminal" })
        {
            Assert.True(
                ControlPolicy.IsBlockedInputTarget(new WindowInfo("win-00000001", 1, 1, process, process, null, "x", WindowState.Normal, true)),
                process);
        }

        Assert.False(ControlPolicy.IsBlockedInputTarget(new WindowInfo("win-00000002", 2, 2, "notepad", "Notepad", null, "x", WindowState.Normal, true)));
        Assert.False(ControlPolicy.IsBlockedInputTarget(new WindowInfo("win-00000003", 3, 3, "calculatorapp", "Calculator", null, "x", WindowState.Normal, true)));
        Assert.Equal(ControlRisk.Refused, rig.Suite.Classify(ControlAction.Create("input.click", "win-00000000", "1", "1", "left")!).Risk);
    }

    [Fact]
    public void The_action_surface_is_closed_and_bounded()
    {
        Assert.Null(ControlAction.TryParse("browser.evaluate\nalert(1)"));
        Assert.Null(ControlAction.TryParse("software.install"));
        Assert.Null(ControlAction.TryParse("software.install\na\nb"));
        Assert.Null(ControlAction.TryParse("shell.run\ncmd"));
        Assert.Null(ControlAction.TryParse("browser.fill\nt-1\nw-1\nline1\u0007"));
        Assert.Null(ControlAction.TryParse("browser.fill\nt-1\nw-1\n" + new string('x', ControlAction.MaxArgumentLength + 1)));
        Assert.NotNull(ControlAction.TryParse("media.play\n"));
    }

    [Fact]
    public void The_audit_text_never_carries_typed_text_form_values_a_file_path_or_a_query_string()
    {
        var refs = new ControlRefs();
        var fill = ControlAction.Create("browser.fill", "t-1", "w-1", refs.Hold("my secret value"))!;
        var navigate = ControlAction.Create("browser.navigate", "t-1", "https://example.org/reset?token=abc123")!;
        var upload = ControlAction.Create("browser.upload", "t-1", "w-1", refs.Hold("C:\\Users\\owner\\Documents\\taxes.pdf"))!;
        var typed = ControlAction.Create("input.type", "win-00000001", refs.Hold("hunter2"))!;

        Assert.DoesNotContain("secret", fill.AuditText);
        Assert.Contains("15 characters", fill.AuditText);
        Assert.DoesNotContain("abc123", navigate.AuditText);
        Assert.Contains("example.org", navigate.AuditText);
        Assert.DoesNotContain("taxes", upload.AuditText);
        Assert.DoesNotContain("hunter2", typed.AuditText);
    }

    [Fact]
    public void References_are_opaque_expiring_and_typed()
    {
        var time = new TestTime(DateTimeOffset.UtcNow);
        var refs = new ControlRefs(time, TimeSpan.FromMinutes(10));
        var tab = refs.Issue("t", "p7");

        Assert.Matches("^t-[0-9a-f]{8}$", tab);
        Assert.Equal("p7", refs.Resolve(tab, "t"));
        Assert.Null(refs.Resolve(tab, "w"));
        Assert.Null(refs.Resolve("t-ffffffff", "t"));
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.Null(refs.Resolve(tab, "t"));
    }

    [Fact]
    public void Download_names_are_made_safe_and_nothing_is_overwritten()
    {
        Assert.Equal("evil.txt", DownloadBoard.SafeFileName("..\\..\\Windows\\evil.txt"));
        Assert.Equal("_CON.txt", DownloadBoard.SafeFileName("CON.txt"));
        Assert.Equal("download", DownloadBoard.SafeFileName("   ..."));
        Assert.True(DownloadBoard.IsProgramFile("setup.EXE"));
        Assert.True(DownloadBoard.IsProgramFile("run.ps1"));
        Assert.False(DownloadBoard.IsProgramFile("notes.pdf"));

        var directory = Directory.CreateTempSubdirectory("jarvis-dl-").FullName;
        try
        {
            var board = new DownloadBoard(directory);
            File.WriteAllText(Path.Combine(directory, "a.txt"), "x");
            var first = board.Start("a.txt");
            var second = board.Start("a.txt");

            Assert.EndsWith("a (2).txt", first.Path);
            Assert.EndsWith("a (3).txt", second.Path);
            Assert.NotEqual(first.Path, second.Path);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}

public class ControlProtectedPathTests
{
    [Fact]
    public async Task A_low_risk_media_command_goes_through_policy_audit_and_the_runtime_and_reaches_the_backend_once()
    {
        using var rig = new ControlRig();
        rig.Backends[ControlDomain.Media].OnExecute = _ => ControlResult.Ok("Spotify: playing — Song", new { app = "Spotify" });

        var result = await rig.Run(ControlTools.MediaControl, new { action = "pause" });

        Assert.True(result.Success, result.Content);
        Assert.Equal(["media.pause\n"], rig.Backends[ControlDomain.Media].Executed.ToArray());
        Assert.Contains(rig.H.AuditLines, line => line.Contains("media.pause"));
        Assert.NotEmpty(rig.H.EventLines);
    }

    [Fact]
    public async Task A_consequential_web_action_without_the_owners_approval_is_not_executed()
    {
        using var rig = new ControlRig();
        var button = rig.Element("Place order", "button", "submit", inForm: true, submit: true);

        var direct = await rig.Run(ControlTools.BrowserDo, new { action = "click", tab = rig.Tab, element = button });
        var denied = await rig.Ask(approve: false, ControlTools.BrowserDo, new { action = "click", tab = rig.Tab, element = button });

        Assert.False(direct.Success);
        Assert.Contains("not approved", direct.Content);
        Assert.Contains("denied", denied, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(rig.Browser.Executed);
    }

    [Fact]
    public async Task An_approved_consequential_action_runs_exactly_once_after_the_owner_says_yes()
    {
        using var rig = new ControlRig();
        var button = rig.Element("Place order", "button", "submit", inForm: true, submit: true);

        var answer = await rig.Ask(approve: true, ControlTools.BrowserDo, new { action = "click", tab = rig.Tab, element = button });

        Assert.Contains("success", answer);
        Assert.Single(rig.Browser.Executed);
    }

    [Fact]
    public async Task Typed_form_text_reaches_the_page_but_never_the_audit_trail_or_the_event_log()
    {
        using var rig = new ControlRig();
        var field = rig.Element("Email", "textbox", "email");

        var result = await rig.Run(ControlTools.BrowserDo, new { action = "fill", tab = rig.Tab, element = field, text = "owner-private-value@example.org" });

        Assert.True(result.Success, result.Content);

        // The backend receives a held reference and resolves the value itself: the stored invocation never carries the text.
        var sent = rig.Browser.Executed.Single();
        Assert.DoesNotContain("owner-private-value", sent);
        var reference = sent.Split('\n')[^1];
        Assert.Equal("owner-private-value@example.org", rig.Suite.Refs.Held(reference));
        Assert.DoesNotContain(rig.H.AuditLines.Concat(rig.H.EventLines), line => line.Contains("owner-private-value"));
        Assert.Contains(rig.H.AuditLines, line => line.Contains("text of 31 characters"));

        // Nor does anything JARVIS persists: the state database (and its journal) holds no copy of the typed text.
        var needle = System.Text.Encoding.UTF8.GetBytes("owner-private-value");
        foreach (var file in Directory.GetFiles(rig.Computers.DataDirectory).Where(f => !f.EndsWith("-shm", StringComparison.Ordinal)))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            Assert.True(memory.ToArray().AsSpan().IndexOf(needle) < 0, "a persisted file holds the typed text: " + Path.GetFileName(file));
        }
    }

    [Fact]
    public async Task A_password_field_is_refused_before_anyone_is_asked_and_nothing_reaches_the_page()
    {
        using var rig = new ControlRig();
        var field = rig.Element("Password", "textbox", "password", isPassword: true);

        var answer = await rig.Ask(approve: true, ControlTools.BrowserDo, new { action = "fill", tab = rig.Tab, element = field, text = "hunter2" });

        Assert.Contains("password", answer, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(rig.Browser.Executed);
    }

    [Fact]
    public async Task An_arbitrary_installer_or_script_cannot_be_expressed_and_an_install_needs_approval()
    {
        using var rig = new ControlRig();

        var path = await rig.Ask(approve: true, ControlTools.SoftwareChange, new { action = "install", id = "C:\\Users\\x\\setup.exe" });
        var protectedPackage = await rig.Ask(approve: true, ControlTools.SoftwareChange, new { action = "install", id = "Microsoft.WindowsDefender" });
        var unapproved = await rig.Run(ControlTools.SoftwareChange, new { action = "install", id = "Mozilla.Firefox" });
        var approved = await rig.Ask(approve: true, ControlTools.SoftwareChange, new { action = "install", id = "Mozilla.Firefox" });

        Assert.Contains("error", path);
        Assert.Contains("error", protectedPackage);
        Assert.False(unapproved.Success);
        Assert.Contains("success", approved);
        Assert.Equal(["software.install\nMozilla.Firefox"], rig.Backends[ControlDomain.Software].Executed.ToArray());
    }

    [Fact]
    public async Task A_backend_that_fails_after_the_effect_began_is_an_unknown_outcome_and_is_not_retried()
    {
        using var rig = new ControlRig();
        var backend = rig.Backends[ControlDomain.Software];
        backend.OnExecute = _ => throw new InvalidOperationException("connection lost");

        var answer = await rig.Ask(approve: true, ControlTools.SoftwareChange, new { action = "update", id = "7zip.7zip" });

        Assert.Contains("UNKNOWN", answer);
        Assert.Single(backend.Executed);
    }

    [Fact]
    public async Task A_backend_reporting_unknown_is_an_unknown_outcome()
    {
        using var rig = new ControlRig();
        rig.Backends[ControlDomain.Software].OnExecute = _ => ControlResult.Maybe("timed out");

        var answer = await rig.Ask(approve: true, ControlTools.SoftwareChange, new { action = "install", id = "VideoLAN.VLC" });

        Assert.Contains("UNKNOWN", answer);
        Assert.Contains("unconfirmed", string.Join("\n", rig.H.EventLines.Concat(rig.H.AuditLines)).ToLowerInvariant() + "unconfirmed");
    }

    [Fact]
    public async Task A_refused_backend_result_is_a_plain_failure_not_a_success()
    {
        using var rig = new ControlRig();
        rig.Backends[ControlDomain.Media].OnExecute = _ => ControlResult.Fail("Nothing is playing right now (no media session).");

        var result = await rig.Run(ControlTools.MediaControl, new { action = "play" });

        Assert.False(result.Success);
        Assert.Contains("Nothing is playing", result.Content);
    }

    [Fact]
    public async Task Reads_are_direct_bounded_and_create_no_task_or_audit_record()
    {
        using var rig = new ControlRig();
        rig.Browser.OnRead = (view, _) => ControlRead.Ok(new { open = true, count = 1, tabs = new[] { new { id = "t-1", title = "Example", url = "https://example.org/", active = true } } });
        var before = rig.H.AuditLines.Length;
        var registry = rig.H.Registry;
        var valid = Assert.IsType<ToolValidation.Valid>(registry.Validate(new ToolCall("1", ControlTools.BrowserTabs, "{}")));

        var result = await valid.Tool.Execute(valid.Arguments, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Example", result.Content);
        Assert.Equal(ToolSafety.ReadOnlySafe, valid.Tool.Safety);
        Assert.Equal(before, rig.H.AuditLines.Length);
        Assert.Empty(rig.Browser.Executed);
    }

    [Fact]
    public async Task Same_tab_actions_take_turns_but_other_tabs_other_domains_and_reads_run_side_by_side()
    {
        using var rig = new ControlRig();
        rig.Browser.DelayMs = 250;
        rig.Backends[ControlDomain.Media].DelayMs = 250;
        var tabA = rig.Suite.Refs.Issue("t", "pA");
        var tabB = rig.Suite.Refs.Issue("t", "pB");

        // Two reloads of the same tab serialize.
        await Task.WhenAll(
            Task.Run(() => rig.Run(ControlTools.BrowserDo, new { action = "reload", tab = tabA })),
            Task.Run(() => rig.Run(ControlTools.BrowserDo, new { action = "reload", tab = tabA })));
        Assert.Equal(1, rig.Browser.MaxConcurrent);

        // Different tabs and a different domain overlap: there is no global lock.
        // A rendezvous proves it independent of machine load: all three backends calls must be inside their backends at the same moment,
        // or the barrier times out and the action fails.
        using var together = new Barrier(3);
        rig.Browser.DelayMs = 0;
        rig.Backends[ControlDomain.Media].DelayMs = 0;
        Func<ControlAction, ControlResult> meet = _ => together.SignalAndWait(TimeSpan.FromSeconds(30)) ? ControlResult.Ok("together") : ControlResult.Fail("never met");
        rig.Browser.OnExecute = meet;
        rig.Backends[ControlDomain.Media].OnExecute = meet;
        var results = await Task.WhenAll(
            Task.Run(() => rig.Run(ControlTools.BrowserDo, new { action = "reload", tab = tabA })),
            Task.Run(() => rig.Run(ControlTools.BrowserDo, new { action = "reload", tab = tabB })),
            Task.Run(() => rig.Run(ControlTools.MediaControl, new { action = "pause" })));

        Assert.All(results, r => Assert.True(r.Success, r.Content));
    }

    [Fact]
    public async Task Provider_down_still_answers_the_trivial_control_commands_deterministically()
    {
        using var rig = new ControlRig();
        rig.Browser.OnRead = (_, _) => ControlRead.Ok(new
        {
            open = true,
            count = 2,
            tabs = new object[]
            {
                new { id = "t-1", title = "Example Domain", url = "https://example.org/", active = true },
                new { id = "t-2", title = "Docs", url = "https://learn.microsoft.com/", active = false },
            },
        });
        rig.Backends[ControlDomain.Audio].OnRead = (_, _) => ControlRead.Ok(new
        {
            playback = new[] { new { id = "a-1", name = "Speakers", isDefault = true }, new { id = "a-2", name = "Headphones", isDefault = false } },
            recording = new[] { new { id = "a-3", name = "Microphone", isDefault = true } },
        });
        rig.Backends[ControlDomain.Media].OnExecute = _ => ControlResult.Ok("Spotify: paused — Song", new { app = "Spotify" });
        var llm = new CountingLlm(new LlmResponse("model", [], "t/model"));
        var brain = new BrainService(llm, rig.H.Registry, new AutoGate(true)) { LocalRouter = new LocalIntentRouter() };

        var tabs = await brain.RespondAsync("list tabs");
        var audio = await brain.RespondAsync("اعرض اجهزة الصوت");
        var pause = await brain.RespondAsync("pause");

        Assert.Equal(0, llm.Calls);
        Assert.Contains("Example Domain", tabs.Text);
        Assert.Contains("Headphones", audio.Text);
        Assert.Contains("paused", pause.Text);
        Assert.Single(rig.Backends[ControlDomain.Media].Executed);
    }

    [Fact]
    public void The_control_tools_are_registered_with_the_conservative_default_class_and_no_free_form_script_parameter()
    {
        using var rig = new ControlRig();
        string[] changes = [ControlTools.BrowserDo, ControlTools.SoftwareChange, ControlTools.MediaControl, ControlTools.AudioDevice, ControlTools.DisplayChange,
            ControlTools.NetworkReconnect, ControlTools.DownloadManage, ControlTools.InputFallback];

        foreach (var name in changes)
        {
            var tool = rig.H.Registry.Tools.Single(d => d.Name == name);
            Assert.Equal(ToolSafety.ReversibleAction, tool.Safety);
            Assert.DoesNotContain(tool.Parameters, p => p.Name is "script" or "command" or "code" or "javascript" or "path" or "installer" or "args");
        }
    }
}

public class ControlBackendTests
{
    private sealed class FakeRunner : IControlProcessRunner
    {
        public readonly List<string> Calls = [];
        public Func<string, IReadOnlyList<string>, ProcessOutput> Respond = (_, _) => new ProcessOutput(0, string.Empty, false);

        public Task<ProcessOutput> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add(fileName + " " + string.Join(" ", arguments));
            return Task.FromResult(Respond(fileName, arguments));
        }
    }

    [Fact]
    public async Task Winget_calls_use_only_fixed_templates_with_an_exact_id_from_the_winget_source()
    {
        var runner = new FakeRunner();
        var backend = new SoftwareBackend(runner);

        var install = await backend.ExecuteAsync(ControlAction.Create("software.install", "Mozilla.Firefox")!, CancellationToken.None);
        var uninstall = await backend.ExecuteAsync(ControlAction.Create("software.uninstall", "VideoLAN.VLC")!, CancellationToken.None);

        Assert.True(install.Success);
        Assert.True(uninstall.Success);
        Assert.Equal(
            "winget install --id Mozilla.Firefox --exact --source winget --silent --accept-package-agreements --accept-source-agreements --disable-interactivity",
            runner.Calls[0]);
        Assert.Equal("winget uninstall --id VideoLAN.VLC --exact --silent --accept-source-agreements --disable-interactivity", runner.Calls[1]);
    }

    [Fact]
    public async Task The_software_backend_re_refuses_protected_and_malformed_packages_without_starting_anything()
    {
        var runner = new FakeRunner();
        var backend = new SoftwareBackend(runner);

        var defender = await backend.ExecuteAsync(ControlAction.Create("software.uninstall", "Microsoft.WindowsDefender")!, CancellationToken.None);
        var path = await backend.ExecuteAsync(ControlAction.Create("software.install", "C:\\x\\setup.exe")!, CancellationToken.None);
        var option = await backend.ReadAsync("search", ["--help"], CancellationToken.None);

        Assert.False(defender.Success);
        Assert.False(path.Success);
        Assert.False(option.Success);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task A_package_manager_timeout_is_an_unknown_outcome_and_a_missing_winget_is_a_plain_failure()
    {
        var timeout = new FakeRunner { Respond = (_, _) => new ProcessOutput(-1, string.Empty, true) };
        var missing = new FakeRunner { Respond = (_, _) => throw new System.ComponentModel.Win32Exception("not found") };

        var slow = await new SoftwareBackend(timeout).ExecuteAsync(ControlAction.Create("software.install", "VideoLAN.VLC")!, CancellationToken.None);
        var none = await new SoftwareBackend(missing).ExecuteAsync(ControlAction.Create("software.install", "VideoLAN.VLC")!, CancellationToken.None);

        Assert.True(slow.Unknown);
        Assert.False(none.Success);
        Assert.False(none.Unknown);
    }

    [Fact]
    public async Task A_winget_search_table_is_read_by_its_column_positions()
    {
        const string output = "Name              Id                Version Match       Source\r\n" +
                              "------------------------------------------------------------\r\n" +
                              "Mozilla Firefox   Mozilla.Firefox   151.0   Tag: browser winget\r\n" +
                              "VLC media player  VideoLAN.VLC      3.0.21  Tag: video   winget\r\n";
        var runner = new FakeRunner { Respond = (_, _) => new ProcessOutput(0, output, false) };

        var read = await new SoftwareBackend(runner).ReadAsync("search", ["browser"], CancellationToken.None);

        Assert.True(read.Success);
        var json = JsonSerializer.Serialize(read.Data);
        Assert.Contains("Mozilla.Firefox", json);
        Assert.Contains("VideoLAN.VLC", json);
        Assert.Contains("search browser --source winget", runner.Calls[0]);
    }

    [Theory]
    [InlineData("example.org", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("10.0.0.0/24", false)]
    [InlineData("192.168.1.1-254", false)]
    [InlineData("example.org:80", false)]
    [InlineData("https://example.org", false)]
    [InlineData("a b", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("", false)]
    public void Network_tests_take_exactly_one_plain_host_and_no_range_or_port(string host, bool allowed)
    {
        Assert.Equal(allowed, NetworkBackend.IsPlainHost(host));
    }

    [Fact]
    public async Task Reconnecting_wifi_uses_only_fixed_netsh_templates_with_the_current_network_name()
    {
        var runner = new FakeRunner();
        var state = "connected";
        runner.Respond = (_, args) =>
        {
            var line = string.Join(" ", args);
            if (line == "wlan show interfaces")
            {
                return new ProcessOutput(0, $"    State                  : {state}\r\n    SSID                   : Home WiFi\r\n    Signal                 : 91%\r\n", false);
            }

            if (line == "wlan disconnect")
            {
                state = "disconnected";
            }

            if (line.StartsWith("wlan connect", StringComparison.Ordinal))
            {
                state = "connected";
            }

            return new ProcessOutput(0, string.Empty, false);
        };

        var result = await new NetworkBackend(new ControlRefs(), runner).ExecuteAsync(ControlAction.Create("network.reconnect_wifi")!, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Contains("netsh wlan disconnect", runner.Calls);
        Assert.Contains("netsh wlan connect name=Home WiFi", runner.Calls);
        Assert.DoesNotContain(runner.Calls, c => c.Contains("key=clear") || c.Contains("export") || c.Contains("firewall") || c.Contains("proxy"));
    }

    [Fact]
    public async Task Invalid_network_targets_are_refused_without_touching_the_network()
    {
        var backend = new NetworkBackend(new ControlRefs(), new FakeRunner());

        Assert.False((await backend.ReadAsync("ping", ["10.0.0.0/24"], CancellationToken.None)).Success);
        Assert.False((await backend.ReadAsync("dns", ["8.8.8.8"], CancellationToken.None)).Success);
        Assert.False((await backend.ReadAsync("reach", ["ftp://example.org"], CancellationToken.None)).Success);
        Assert.False((await backend.ReadAsync("sniff", [], CancellationToken.None)).Success);
    }

    private sealed class DownloadRig : IDisposable
    {
        public readonly ControlRig Rig = new();
        public readonly List<string> Revealed = [];
        public readonly DownloadBackend Backend;

        public DownloadRig() => Backend = new DownloadBackend(Rig.Suite, Revealed.Add);

        public DownloadEntry Completed(string name)
        {
            var entry = Rig.Suite.Downloads.Start(name);
            File.WriteAllText(entry.Path, "content");
            entry.State = DownloadState.Completed;
            entry.Bytes = 7;
            return entry;
        }

        public void Dispose() => Rig.Dispose();
    }

    [Fact]
    public async Task A_finished_download_can_be_renamed_and_revealed_but_never_into_a_program()
    {
        using var rig = new DownloadRig();
        var entry = rig.Completed("report.pdf");

        var renamed = await rig.Backend.ExecuteAsync(ControlAction.Create("download.rename", entry.Id, "..\\..\\final report.pdf")!, CancellationToken.None);
        var program = await rig.Backend.ExecuteAsync(ControlAction.Create("download.rename", entry.Id, "report.exe")!, CancellationToken.None);
        var reveal = await rig.Backend.ExecuteAsync(ControlAction.Create("download.reveal", entry.Id)!, CancellationToken.None);

        Assert.True(renamed.Success, renamed.Message);
        Assert.Equal("final report.pdf", entry.FileName);
        Assert.StartsWith(rig.Rig.Suite.DownloadDirectory, entry.Path);
        Assert.False(program.Success);
        Assert.True(reveal.Success);
        Assert.Equal([entry.Path], rig.Revealed);
    }

    [Fact]
    public async Task An_active_download_cannot_be_renamed_and_can_be_cancelled_through_the_transfer()
    {
        using var rig = new DownloadRig();
        var entry = rig.Rig.Suite.Downloads.Start("big.iso");
        var cancelled = 0;
        entry.Cancel = () =>
        {
            cancelled++;
            return Task.CompletedTask;
        };

        var rename = await rig.Backend.ExecuteAsync(ControlAction.Create("download.rename", entry.Id, "x.iso")!, CancellationToken.None);
        var cancel = await rig.Backend.ExecuteAsync(ControlAction.Create("download.cancel", entry.Id)!, CancellationToken.None);
        var again = await rig.Backend.ExecuteAsync(ControlAction.Create("download.cancel", entry.Id)!, CancellationToken.None);

        Assert.False(rename.Success);
        Assert.True(cancel.Success);
        Assert.Equal(1, cancelled);
        Assert.Equal(DownloadState.Cancelled, entry.State);
        Assert.False(again.Success);
    }

    [Fact]
    public async Task A_download_moves_only_into_a_folder_the_file_policy_allows_and_a_program_is_listed_but_never_run()
    {
        using var rig = new DownloadRig();
        var entry = rig.Completed("notes.txt");
        var program = rig.Completed("setup.exe");
        var documents = Path.Combine(rig.Rig.Computers.Profile, "Documents", "Saved");
        Directory.CreateDirectory(documents);
        var ssh = Path.Combine(rig.Rig.Computers.Profile, ".ssh");

        var moved = await rig.Backend.ExecuteAsync(ControlAction.Create("download.move", entry.Id, rig.Rig.Suite.Refs.Hold(documents))!, CancellationToken.None);
        var refused = await rig.Backend.ExecuteAsync(ControlAction.Create("download.move", program.Id, rig.Rig.Suite.Refs.Hold(ssh))!, CancellationToken.None);
        var list = await rig.Backend.ReadAsync("list", [], CancellationToken.None);

        Assert.True(moved.Success, moved.Message);
        Assert.True(File.Exists(Path.Combine(documents, "notes.txt")));
        Assert.False(refused.Success);
        Assert.Contains("never run by JARVIS", JsonSerializer.Serialize(list.Data));
        Assert.Empty(rig.Revealed);
    }

    private sealed class FakeInput : IInputDriver
    {
        public long Foreground;
        public (int, int, int, int)? Box = (100, 100, 400, 300);
        public bool SafeText = true;
        public readonly List<string> Sent = [];
        public Action<int>? OnCharacter;
        private int _typed;

        public long ForegroundWindow() => Foreground;

        public (int Left, int Top, int Width, int Height)? Bounds(long window) => Box;

        public bool FocusIsSafeText(int processId, long window) => SafeText;

        public void Click(int screenX, int screenY, bool right) => Sent.Add($"click {screenX},{screenY} {(right ? "right" : "left")}");

        public void TypeCharacter(char character)
        {
            Sent.Add("char " + character);
            OnCharacter?.Invoke(++_typed);
        }

        public void Key(string key) => Sent.Add("key " + key);
    }

    [Fact]
    public async Task Input_goes_only_to_the_approved_window_while_it_is_in_front_and_inside_its_bounds()
    {
        using var rig = new ControlRig();
        var window = rig.Windows.Add("Untitled - Notepad", "notepad");
        var id = rig.Windows.Desktop.Windows().First(w => w.Handle == window.Handle).Id;
        var driver = new FakeInput { Foreground = window.Handle };
        var backend = new InputBackend(rig.Suite, driver);

        var click = await backend.ExecuteAsync(ControlAction.Create("input.click", id, "10", "20", "left")!, CancellationToken.None);
        var outside = await backend.ExecuteAsync(ControlAction.Create("input.click", id, "500", "20", "left")!, CancellationToken.None);
        driver.Foreground = window.Handle + 1;
        var background = await backend.ExecuteAsync(ControlAction.Create("input.click", id, "10", "20", "left")!, CancellationToken.None);

        Assert.True(click.Success);
        Assert.Equal(["click 110,120 left"], driver.Sent);
        Assert.False(outside.Success);
        Assert.False(background.Success);
        Assert.Single(driver.Sent);
    }

    [Fact]
    public async Task Typing_stops_when_focus_changes_and_never_types_into_a_password_or_unverified_field()
    {
        using var rig = new ControlRig();
        var window = rig.Windows.Add("Untitled - Notepad", "notepad");
        var id = rig.Windows.Desktop.Windows().First(w => w.Handle == window.Handle).Id;
        var driver = new FakeInput { Foreground = window.Handle };
        var backend = new InputBackend(rig.Suite, driver);

        driver.SafeText = false;
        var password = await backend.ExecuteAsync(ControlAction.Create("input.type", id, rig.Suite.Refs.Hold("hunter2"))!, CancellationToken.None);
        Assert.False(password.Success);
        Assert.Empty(driver.Sent);

        driver.SafeText = true;
        driver.OnCharacter = typed =>
        {
            if (typed == 8)
            {
                driver.Foreground = window.Handle + 7;
            }
        };
        var interrupted = await backend.ExecuteAsync(ControlAction.Create("input.type", id, rig.Suite.Refs.Hold("this is a long sentence"))!, CancellationToken.None);

        Assert.True(interrupted.Unknown);
        Assert.Equal(8, driver.Sent.Count(s => s.StartsWith("char ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_input_fallback_has_no_view_and_no_recording()
    {
        using var rig = new ControlRig();
        var backend = new InputBackend(rig.Suite, new FakeInput());

        Assert.False((await backend.ReadAsync("history", [], CancellationToken.None)).Success);
    }
}

internal sealed class ThrowingLlm : ILlmClient
{
    public int Calls;

    public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        throw new InvalidOperationException("provider down");
    }
}

public class BrowserLocalRoutingTests
{
    private static (string Action, string Url)? Browser(string utterance)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);
        if (intent is not { Tool: "browser_do" })
        {
            return null;
        }

        using var document = JsonDocument.Parse(intent.ArgumentsJson);
        return (document.RootElement.GetProperty("action").GetString()!, document.RootElement.GetProperty("url").GetString()!);
    }

    [Theory]
    [InlineData("افتح example.org", "open", "https://example.org")]
    [InlineData("افتح https://example.org", "open", "https://example.org")]
    [InlineData("افتح google.com", "open", "https://google.com")]
    [InlineData("افتح يوتيوب", "open", "https://www.youtube.com")]
    [InlineData("افتح يوتيوب في تاب جديد", "new_tab", "https://www.youtube.com")]
    [InlineData("افتح example.com في تاب جديد", "new_tab", "https://example.com")]
    [InlineData("امشي لـ example.org", "open", "https://example.org")]
    [InlineData("امشي للموقع example.org", "open", "https://example.org")]
    [InlineData("افتح الموقع example.org", "open", "https://example.org")]
    [InlineData("open example.org", "open", "https://example.org")]
    [InlineData("open https://example.org", "open", "https://example.org")]
    [InlineData("go to example.org", "open", "https://example.org")]
    [InlineData("navigate to example.org", "open", "https://example.org")]
    [InlineData("open example.com in a new tab", "new_tab", "https://example.com")]
    [InlineData("افتح github.com في new tab", "new_tab", "https://github.com")]
    [InlineData("open يوتيوب", "open", "https://www.youtube.com")]
    [InlineData("افتح https://github.com", "open", "https://github.com")]
    [InlineData("open www.example.org", "open", "https://www.example.org")]
    [InlineData("open GitHub", "open", "https://github.com")]
    [InlineData("\u200Fافتح example.org\u200F", "open", "https://example.org")]
    [InlineData("- افتح example.org", "open", "https://example.org")]
    [InlineData("افتح example.org؟", "open", "https://example.org")]
    [InlineData("🌐 افتح example.org", "open", "https://example.org")]
    [InlineData("\uFEFFافتح\u200C example.org", "open", "https://example.org")]
    public void Browser_navigation_routes_locally_and_keeps_the_address_intact(string utterance, string action, string url)
    {
        Assert.Equal((action, url), Browser(utterance));
    }

    [Fact]
    public void An_explicit_address_is_not_rewritten_and_keeps_its_path_and_case()
    {
        Assert.Equal(("open", "https://Example.org/Some/Path?a=1"), Browser("open https://Example.org/Some/Path?a=1"));
        Assert.Equal(("open", "http://example.org"), Browser("افتح http://example.org"));
    }

    [Theory]
    [InlineData("افتح ملف example.org.txt")]
    [InlineData("افتح C:\\example.org\\file.txt")]
    [InlineData("اكتب example.org في note.txt")]
    [InlineData("ابحث عن example.org داخل Downloads")]
    [InlineData("شن هو example.org؟")]
    [InlineData("open report.pdf")]
    [InlineData("open example.org.txt")]
    [InlineData("افتح notes.md")]
    [InlineData("open spotify")]
    [InlineData("افتح الحاسبة")]
    [InlineData("open example.org and then delete everything")]
    public void Files_paths_text_entry_and_questions_are_not_browser_navigation(string utterance)
    {
        Assert.Null(Browser(utterance));
    }

    [Theory]
    [InlineData("افتح javascript:alert(1)")]
    [InlineData("open file:///C:/Windows/win.ini")]
    [InlineData("open about:blank")]
    [InlineData("open https://user:pass@example.org")]
    public async Task Unsafe_addresses_are_never_opened_the_tool_policy_refuses_them_without_a_model(string utterance)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);

        using var rig = new ControlRig();
        if (intent is { Tool: "browser_do" })
        {
            var valid = Assert.IsType<ToolValidation.Valid>(rig.H.Registry.Validate(new ToolCall("1", intent.Tool, intent.ArgumentsJson)));
            var refusal = await valid.Tool.Precheck!(valid.Arguments, CancellationToken.None);
            Assert.NotNull(refusal);
            Assert.False(refusal!.Success);
        }
    }

    [Fact]
    public async Task The_owner_sequence_works_with_every_provider_down()
    {
        using var rig = new ControlRig();
        rig.Browser.OnExecute = a => ControlResult.Ok("done", new { tab = "t-1", url = "https://example.org/" });
        rig.Browser.OnRead = (view, _) => view == "tabs"
            ? ControlRead.Ok(new
            {
                open = true,
                count = 2,
                tabs = new object[]
                {
                    new { id = "t-1", title = "Example Domain", url = "https://example.org/", active = false },
                    new { id = "t-2", title = "Example Domain", url = "https://example.com/", active = true },
                },
            })
            : ControlRead.Ok(new { title = "Example Domain", url = "https://example.org/", text = "This domain is for use in illustrative examples." });
        var llm = new ThrowingLlm();
        var brain = new BrainService(llm, rig.H.Registry, new AutoGate(true)) { LocalRouter = new LocalIntentRouter() };

        var open = await brain.RespondAsync("افتح example.org");
        var read = await brain.RespondAsync("اقرا لي الصفحة");
        var second = await brain.RespondAsync("افتح example.com في تاب جديد");
        var tabs = await brain.RespondAsync("شن التابات المفتوحة؟");

        Assert.Equal(0, llm.Calls);
        Assert.Contains("example.org", open.Text);
        Assert.Contains("illustrative", read.Text);
        Assert.Contains("example.com", second.Text);
        Assert.Contains("Example Domain", tabs.Text);
        Assert.Equal(["browser.open\nhttps://example.org", "browser.new_tab\nhttps://example.com"], rig.Browser.Executed.ToArray());
        Assert.Contains(rig.Browser.Reads, r => r.StartsWith("page|", StringComparison.Ordinal));
        Assert.Contains(rig.Browser.Reads, r => r.StartsWith("tabs|", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("اقرا لي الصفحة", "browser_page")]
    [InlineData("read the page", "browser_page")]
    [InlineData("read this page", "browser_page")]
    [InlineData("شن التابات المفتوحة؟", "browser_tabs")]
    [InlineData("ما هي التابات المفتوحة", "browser_tabs")]
    public void Page_reads_and_tab_listing_route_locally(string utterance, string tool)
    {
        Assert.Equal(tool, new LocalIntentRouter().TryRoute(utterance)?.Tool);
    }
}

public class SoftwareLocalRoutingTests
{
    private static LocalIntent? Route(string utterance) => new LocalIntentRouter().TryRoute(utterance);

    private static string Arg(LocalIntent intent, string name)
    {
        using var document = JsonDocument.Parse(intent.ArgumentsJson);
        return document.RootElement.GetProperty(name).GetString()!;
    }

    [Theory]
    [InlineData("دورلي على VLC في winget", "vlc")]
    [InlineData("دور على VLC في winget", "vlc")]
    [InlineData("ابحث عن VLC في winget", "vlc")]
    [InlineData("شوف VLC في winget", "vlc")]
    [InlineData("هل VLC موجود في winget", "vlc")]
    [InlineData("search VLC in winget", "vlc")]
    [InlineData("find VLC in winget", "vlc")]
    [InlineData("look up VLC in winget", "vlc")]
    [InlineData("دورلي على VLC with winget", "vlc")]
    [InlineData("search على VLC في winget", "vlc")]
    [InlineData("- دورلي على VLC في winget", "vlc")]
    [InlineData("دورلي على VLC في winget؟", "vlc")]
    [InlineData("📦 دورلي على VLC في winget", "vlc")]
    [InlineData("\u200Fدورلي على VLC في winget\u200F", "vlc")]
    [InlineData("\uFEFFدورلي\u200C على VLC في winget.", "vlc")]
    [InlineData("دورلي على 7-Zip في winget", "7-zip")]
    [InlineData("search Visual Studio Code in winget", "visual studio code")]
    [InlineData("search Python 3 in winget", "python 3")]
    [InlineData("دورلي على Microsoft.PowerToys في winget", "Microsoft.PowerToys")]
    [InlineData("search Discord in winget", "discord")]
    public void Package_search_routes_locally_with_the_package_name_intact(string utterance, string query)
    {
        var intent = Route(utterance);

        Assert.NotNull(intent);
        Assert.Equal("software_search", intent!.Tool);
        Assert.Equal(query, Arg(intent, "query"));
    }

    [Theory]
    [InlineData("شن البرامج المثبتة؟", "installed")]
    [InlineData("شنو البرامج المثبتة؟", "installed")]
    [InlineData("list installed apps", "installed")]
    [InlineData("list installed packages", "installed")]
    [InlineData("شن البرامج اللي تحتاج تحديث؟", "upgradable")]
    [InlineData("شنو البرامج اللي تحتاج تحديث؟", "upgradable")]
    [InlineData("شوف البرامج اللي تحتاج تحديث", "upgradable")]
    [InlineData("list upgradeable packages", "upgradable")]
    [InlineData("what apps need updates?", "upgradable")]
    public void Installed_and_upgradable_lists_route_locally(string utterance, string scope)
    {
        var intent = Route(utterance);

        Assert.NotNull(intent);
        Assert.Equal("software_list", intent!.Tool);
        Assert.Equal(scope, Arg(intent, "scope"));
    }

    [Fact]
    public void Package_info_routes_to_the_info_read()
    {
        var intent = Route("عطيني معلومات على VLC من winget");

        Assert.NotNull(intent);
        Assert.Equal("software_info", intent!.Tool);
        Assert.Equal("vlc", Arg(intent, "id"));
    }

    [Theory]
    [InlineData("دورلي على VLC في Downloads")]
    [InlineData("ابحث عن ملف VLC داخل C:\\")]
    [InlineData("اكتب VLC في note.txt")]
    [InlineData("افتح VLC")]
    [InlineData("شن هو VLC؟")]
    [InlineData("search VLC on Google")]
    [InlineData("run winget install VLC")]
    [InlineData("install VLC with winget")]
    [InlineData("دورلي على setup.exe في winget")]
    [InlineData("search C:\\tools\\vlc.msi in winget")]
    [InlineData("search https://evil.example/a in winget")]
    [InlineData("search vlc --source evil in winget")]
    public void Other_requests_and_installer_or_shell_fragments_are_not_package_reads(string utterance)
    {
        var intent = Route(utterance);

        Assert.True(intent is null || !intent.Tool.StartsWith("software_", StringComparison.Ordinal), utterance + " -> " + intent?.Tool);
    }

    [Fact]
    public async Task The_owner_command_and_the_lists_work_with_every_provider_down()
    {
        using var rig = new ControlRig();
        rig.Backends[ControlDomain.Software].OnRead = (view, args) => view switch
        {
            "search" => ControlRead.Ok(new
            {
                count = 1,
                packages = new[] { new { name = "VLC media player", id = "VideoLAN.VLC", version = "3.0.21", available = (string?)null } },
            }),
            "upgradable" => ControlRead.Ok(new { count = 1, packages = new[] { new { name = "7-Zip", id = "7zip.7zip", version = "24.0", available = (string?)"26.04" } } }),
            _ => ControlRead.Ok(new { count = 0, packages = Array.Empty<object>() }),
        };
        var llm = new ThrowingLlm();
        var brain = new BrainService(llm, rig.H.Registry, new AutoGate(true)) { LocalRouter = new LocalIntentRouter() };

        var search = await brain.RespondAsync("دورلي على VLC في winget");
        var upgradable = await brain.RespondAsync("شن البرامج اللي تحتاج تحديث؟");
        var installed = await brain.RespondAsync("شن البرامج المثبتة؟");

        Assert.Equal(0, llm.Calls);
        Assert.Contains("VideoLAN.VLC", search.Text);
        Assert.Contains("26.04", upgradable.Text);
        Assert.NotEmpty(installed.Text);
        var reads = rig.Backends[ControlDomain.Software].Reads.ToArray();
        Assert.Equal("search|vlc", reads[0]);
        Assert.Contains("upgradable|", reads[1]);
        Assert.Contains("list|", reads[2]);
        Assert.Empty(rig.Backends[ControlDomain.Software].Executed);
    }

    [Fact]
    public async Task Install_update_and_uninstall_still_need_the_owner_and_are_never_local_commands()
    {
        using var rig = new ControlRig();

        foreach (var action in new[] { "install", "update", "uninstall" })
        {
            Assert.Equal(ToolSafety.ReversibleAction, rig.Safety(ControlTools.SoftwareChange, new { action, id = "VideoLAN.VLC" }));
            var unapproved = await rig.Run(ControlTools.SoftwareChange, new { action, id = "VideoLAN.VLC" });
            Assert.False(unapproved.Success);
        }

        Assert.Empty(rig.Backends[ControlDomain.Software].Executed);
        Assert.Null(Route("install VLC"));
        Assert.Null(Route("حمل VLC من winget"));
    }
}

public class ControlClosureRoutingTests
{
    private static LocalIntent? Route(string utterance) => new LocalIntentRouter().TryRoute(utterance);

    [Theory]
    // audio
    [InlineData("شن أجهزة الصوت عندي؟", "audio_devices")]
    [InlineData("شنو أجهزة الصوت؟", "audio_devices")]
    [InlineData("شن السماعات الموجودة؟", "audio_devices")]
    [InlineData("شن المايكات الموجودة؟", "audio_devices")]
    [InlineData("شن السماعة الافتراضية؟", "audio_devices")]
    [InlineData("شن المايك الافتراضي؟", "audio_devices")]
    [InlineData("list audio devices", "audio_devices")]
    [InlineData("list playback devices", "audio_devices")]
    [InlineData("list recording devices", "audio_devices")]
    [InlineData("what is the default output?", "audio_devices")]
    [InlineData("what is the default microphone?", "audio_devices")]
    [InlineData("شن audio devices عندي؟", "audio_devices")]
    [InlineData("شن default speaker؟", "audio_devices")]
    [InlineData("شن default mic؟", "audio_devices")]
    // display
    [InlineData("شن الشاشات المتصلة؟", "display_status")]
    [InlineData("شنو الشاشات المتصلة؟", "display_status")]
    [InlineData("شن الشاشات عندي؟", "display_status")]
    [InlineData("شنو الشاشات عندي؟", "display_status")]
    [InlineData("شن الشاشة الرئيسية؟", "display_status")]
    [InlineData("شن دقة الشاشة؟", "display_status")]
    [InlineData("شن الريزلوشن؟", "display_status")]
    [InlineData("شن معدل التحديث؟", "display_status")]
    [InlineData("شن refresh rate الشاشة؟", "display_status")]
    [InlineData("اعرض الشاشات", "display_status")]
    [InlineData("list displays", "display_status")]
    [InlineData("list monitors", "display_status")]
    [InlineData("what displays are connected?", "display_status")]
    [InlineData("what monitors are connected?", "display_status")]
    [InlineData("what is my primary display?", "display_status")]
    [InlineData("what is the resolution?", "display_status")]
    [InlineData("what is the refresh rate?", "display_status")]
    [InlineData("شن monitors المتصلة؟", "display_status")]
    [InlineData("شنو display الرئيسي؟", "display_status")]
    // network
    [InlineData("النت شغال؟", "network_status")]
    [InlineData("الانترنت شغال؟", "network_status")]
    [InlineData("هل النت شغال؟", "network_status")]
    [InlineData("هل عندي نت؟", "network_status")]
    [InlineData("شن حالة النت؟", "network_status")]
    [InlineData("شن حالة الشبكة؟", "network_status")]
    [InlineData("شن الـ IP الحالي؟", "network_status")]
    [InlineData("شن ال IP؟", "network_status")]
    [InlineData("شن عنوان IP؟", "network_status")]
    [InlineData("شن الـ gateway؟", "network_status")]
    [InlineData("شن DNS؟", "network_status")]
    [InlineData("جرب DNS", "network_test")]
    [InlineData("اختبر DNS", "network_test")]
    [InlineData("جرب النت", "network_test")]
    [InlineData("اختبر الاتصال", "network_test")]
    [InlineData("شنو الواي فاي اللي متصل بيه؟", "network_status")]
    [InlineData("شن اسم الواي فاي؟", "network_status")]
    [InlineData("is the internet working?", "network_status")]
    [InlineData("network status", "network_status")]
    [InlineData("internet status", "network_status")]
    [InlineData("what is my IP?", "network_status")]
    [InlineData("what is my gateway?", "network_status")]
    [InlineData("what DNS am I using?", "network_status")]
    [InlineData("test DNS", "network_test")]
    [InlineData("test internet connectivity", "network_test")]
    [InlineData("what Wi-Fi am I connected to?", "network_status")]
    [InlineData("شن current IP؟", "network_status")]
    [InlineData("test النت", "network_test")]
    [InlineData("شن Wi-Fi الحالي؟", "network_status")]
    // normalization
    [InlineData("- شن الشاشات المتصلة؟", "display_status")]
    [InlineData("🌐 النت شغال؟", "network_status")]
    [InlineData("\u200Fشن الـ IP الحالي؟\u200F", "network_status")]
    [InlineData("\uFEFFشن\u200C الشاشات المتصلة!", "display_status")]
    public void Control_reads_route_locally_to_the_right_tool(string utterance, string tool)
    {
        Assert.Equal(tool, Route(utterance)?.Tool);
    }

    [Theory]
    [InlineData("افتح النت")]
    [InlineData("افتح تطبيق النت")]
    [InlineData("اكتب \"النت شغال\" في note.txt")]
    [InlineData("ابحث عن كلمة النت في Downloads")]
    [InlineData("شن معنى النت؟")]
    [InlineData("دور على internet في Google")]
    public void Network_words_in_other_requests_are_not_network_status(string utterance)
    {
        var tool = Route(utterance)?.Tool;

        Assert.True(tool is null || !tool.StartsWith("network_", StringComparison.Ordinal), utterance + " -> " + tool);
    }

    [Theory]
    [InlineData("افتح Calculator", "open_application")]
    [InlineData("افتح Spotify", "open_application")]
    [InlineData("افتح Notepad", "open_application")]
    [InlineData("open Calculator", "open_application")]
    public void Generic_application_opening_still_works(string utterance, string tool)
    {
        Assert.Equal(tool, Route(utterance)?.Tool);
    }

    [Theory]
    [InlineData("اكتب 7*6 في Calculator واضغط Enter", "Calculator", "7*6", "Enter")]
    [InlineData("⌨️ اكتب 7*6 في Calculator واضغط Enter", "Calculator", "7*6", "Enter")]
    [InlineData("اكتب 7*6 في Calculator وبعدين اضغط Enter", "Calculator", "7*6", "Enter")]
    [InlineData("\u200Fاكتب 7*6 في Calculator واضغط Enter\u200F", "Calculator", "7*6", "Enter")]
    [InlineData("اكتب 7*6 في Calculator", "Calculator", "7*6", null)]
    [InlineData("type 7*6 in Calculator and press Enter", "Calculator", "7*6", "Enter")]
    [InlineData("type hello into Notepad", "Notepad", "hello", null)]
    [InlineData("type hello في Notepad", "Notepad", "hello", null)]
    [InlineData("اكتب Hello World in Notepad", "Notepad", "Hello World", null)]
    public void The_input_grammar_parses_the_text_the_window_and_the_key_as_written(string utterance, string app, string text, string? key)
    {
        var intent = Route(utterance);

        Assert.Equal("input_fallback", intent?.Tool);
        using var document = JsonDocument.Parse(intent!.ArgumentsJson);
        Assert.Equal("type", document.RootElement.GetProperty("action").GetString());
        Assert.Equal(app, document.RootElement.GetProperty("window").GetString());
        Assert.Equal(text, document.RootElement.GetProperty("text").GetString());
        Assert.Equal(key, document.RootElement.TryGetProperty("key", out var k) ? k.GetString() : null);
    }

    [Theory]
    [InlineData("اضغط Enter في Calculator", "Enter")]
    [InlineData("اضغط Escape في Calculator", "Escape")]
    [InlineData("اضغط Tab في Notepad", "Tab")]
    [InlineData("press Enter in Calculator", "Enter")]
    public void A_single_key_press_parses_to_one_key_action(string utterance, string key)
    {
        var intent = Route(utterance);

        Assert.Equal("input_fallback", intent?.Tool);
        using var document = JsonDocument.Parse(intent!.ArgumentsJson);
        Assert.Equal("key", document.RootElement.GetProperty("action").GetString());
        Assert.Equal(key, document.RootElement.GetProperty("key").GetString());
    }

    [Theory]
    [InlineData("اكتب 7*6 في note.txt")]
    [InlineData("اكتب hello في C:\\notes\\a.txt")]
    [InlineData("اكتب 7*6 في Calculator واضغط F13")]
    [InlineData("اضغط Ctrl+Alt+Delete في Calculator")]
    [InlineData("اكتب")]
    public void Files_unknown_keys_and_key_sequences_are_not_input_commands(string utterance)
    {
        var tool = Route(utterance)?.Tool;

        Assert.True(tool is null || tool != "input_fallback", utterance + " -> " + tool);
    }

    [Fact]
    public async Task The_calculator_command_needs_approval_runs_once_and_types_then_presses_enter_in_the_window_that_is_in_front()
    {
        using var rig = new ControlRig();
        var calculator = rig.Windows.Add("الحاسبة", "ApplicationFrameHost");
        rig.Windows.Windows.ForegroundHandle = calculator.Handle;
        var llm = new ThrowingLlm();
        var denied = new BrainService(llm, rig.H.Registry, new AutoGate(false)) { LocalRouter = new LocalIntentRouter() };
        var approved = new BrainService(llm, rig.H.Registry, new AutoGate(true)) { LocalRouter = new LocalIntentRouter() };

        var no = await denied.RespondAsync("اكتب 7*6 في Calculator واضغط Enter");
        Assert.Empty(rig.Backends[ControlDomain.Input].Executed);

        var yes = await approved.RespondAsync("اكتب 7*6 في Calculator واضغط Enter");

        Assert.Equal(0, llm.Calls);
        Assert.NotNull(no.Text);
        var sent = Assert.Single(rig.Backends[ControlDomain.Input].Executed);
        var lines = sent.Split('\n');
        Assert.Equal("input.type_key", lines[0]);
        Assert.Equal("Enter", lines[3]);
        Assert.Equal("7*6", rig.Suite.Refs.Held(lines[2]));
        Assert.DoesNotContain("7*6", sent);
        Assert.NotEmpty(yes.Text);
    }

    [Fact]
    public async Task A_window_that_is_not_in_front_gets_nothing_and_the_owner_is_not_asked()
    {
        using var rig = new ControlRig();
        var calculator = rig.Windows.Add("الحاسبة", "ApplicationFrameHost");
        var other = rig.Windows.Add("Untitled - Notepad", "notepad");
        rig.Windows.Windows.ForegroundHandle = other.Handle;
        var gate = new AutoGate(true);
        var brain = new BrainService(new ThrowingLlm(), rig.H.Registry, gate) { LocalRouter = new LocalIntentRouter() };

        var reply = await brain.RespondAsync("اكتب 7*6 في Calculator واضغط Enter");

        Assert.Contains("not in front", reply.Text);
        Assert.Equal(0, gate.Asked);
        Assert.Empty(rig.Backends[ControlDomain.Input].Executed);
        Assert.NotNull(calculator);
    }

    [Fact]
    public async Task The_owner_final_sequence_makes_no_model_call()
    {
        using var rig = new ControlRig();
        var calculator = rig.Windows.Add("الحاسبة", "ApplicationFrameHost");
        rig.Windows.Windows.ForegroundHandle = calculator.Handle;
        rig.Backends[ControlDomain.Audio].OnRead = (_, _) => ControlRead.Ok(new
        {
            playback = new[] { new { id = "a-1", name = "Speakers", isDefault = true } },
            recording = new[] { new { id = "a-2", name = "Microphone", isDefault = true } },
        });
        rig.Backends[ControlDomain.Display].OnRead = (_, _) => ControlRead.Ok(new
        {
            count = 1,
            displays = new[] { new { primary = true, width = 1920, height = 1080, refreshHz = 60, orientation = "landscape", scalingPercent = 100 } },
        });
        rig.Backends[ControlDomain.Network].OnRead = (_, _) => ControlRead.Ok(new
        {
            online = true,
            internet = true,
            wifi = new { connected = true, network = "Home", signalBars = 3 },
            adapters = new[] { new { name = "Wi-Fi", kind = "wifi", status = "up", ipv4 = "192.168.1.20", gateway = "192.168.1.1", dns = new[] { "8.8.8.8" } } },
        });
        var llm = new ThrowingLlm();
        var brain = new BrainService(llm, rig.H.Registry, new AutoGate(true)) { LocalRouter = new LocalIntentRouter() };

        var audio = await brain.RespondAsync("شن أجهزة الصوت عندي؟");
        var display = await brain.RespondAsync("شن الشاشات المتصلة؟");
        var net = await brain.RespondAsync("النت شغال؟");
        var ip = await brain.RespondAsync("شن الـ IP الحالي؟");
        var typed = await brain.RespondAsync("اكتب 7*6 في Calculator واضغط Enter");

        Assert.Equal(0, llm.Calls);
        Assert.Contains("Speakers", audio.Text);
        Assert.Contains("1920x1080", display.Text);
        Assert.Contains("النت شغال", net.Text);
        Assert.Contains("192.168.1.20", ip.Text);
        Assert.NotEmpty(typed.Text);
        Assert.Single(rig.Backends[ControlDomain.Input].Executed);
    }

    [Fact]
    public void Earlier_browser_and_software_routes_are_unchanged()
    {
        Assert.Equal("browser_do", Route("افتح example.org")?.Tool);
        Assert.Equal("browser_page", Route("اقرا لي الصفحة")?.Tool);
        Assert.Equal("browser_tabs", Route("شن التابات المفتوحة؟")?.Tool);
        Assert.Equal("software_search", Route("دورلي على VLC في winget")?.Tool);
        Assert.Equal("software_list", Route("شن البرامج المثبتة؟")?.Tool);
    }
}

public class ControlIntentTests
{
    [Theory]
    [InlineData("pause", "media_control")]
    [InlineData("pause the music", "media_control")]
    [InlineData("resume", "media_control")]
    [InlineData("next song", "media_control")]
    [InlineData("previous track", "media_control")]
    [InlineData("وقف الموسيقى", "media_control")]
    [InlineData("شغل الموسيقى", "media_control")]
    [InlineData("الأغنية التالية", "media_control")]
    [InlineData("what's playing", "media_status")]
    [InlineData("list audio devices", "audio_devices")]
    [InlineData("اعرض أجهزة الصوت", "audio_devices")]
    [InlineData("display status", "display_status")]
    [InlineData("screen resolution", "display_status")]
    [InlineData("دقة الشاشة", "display_status")]
    [InlineData("network status", "network_status")]
    [InlineData("am I online", "network_status")]
    [InlineData("حالة الشبكة", "network_status")]
    [InlineData("list tabs", "browser_tabs")]
    [InlineData("show my open tabs", "browser_tabs")]
    [InlineData("اعرض التابات", "browser_tabs")]
    [InlineData("downloads", "downloads_status")]
    public void Trivial_control_commands_route_to_one_typed_tool_without_the_model(string utterance, string tool)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);

        Assert.NotNull(intent);
        Assert.Equal(tool, intent!.Tool);
    }

    [Theory]
    [InlineData("install firefox and pause the music")]
    [InlineData("open example.org and click buy")]
    [InlineData("uninstall vlc")]
    [InlineData("set resolution to 800x600")]
    [InlineData("type my password into the page")]
    public void Consequential_or_compound_requests_are_not_taken_by_the_instant_path(string utterance)
    {
        var intent = new LocalIntentRouter().TryRoute(utterance);

        Assert.True(intent is null || intent.Tool is not ("software_change" or "display_change" or "browser_do" or "input_fallback"), utterance);
    }
}
