using System.Text.Json;
using Jarvis.Application.Ports;
using Jarvis.Brain;
using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

public class ApplicationCatalogTests
{
    private static ApplicationCatalog Catalog() => TestApps.Create();

    private static AppEntry Unique(string query) => Assert.IsType<AppResolution.Unique>(Catalog().Resolve(query)).App;

    [Fact]
    public void Noise_such_as_uninstallers_and_help_links_is_not_in_the_catalog()
    {
        var names = Catalog().Search(string.Empty, 100).Select(a => a.DisplayName).ToArray();
        Assert.DoesNotContain(names, n => n.Contains("Uninstall", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Help", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Spotify", names);
        Assert.True(ApplicationNoise.IsNoise("Uninstall IDM"));
        Assert.True(ApplicationNoise.IsNoise("Revo Uninstaller Pro Help"));
        Assert.True(ApplicationNoise.IsNoise("Foo على الإنترنت"));
        Assert.False(ApplicationNoise.IsNoise("Spotify"));
    }

    [Fact]
    public void Ids_are_stable_opaque_and_derived_only_from_the_launch_target()
    {
        var first = Unique("spotify");
        var second = Unique("Spotify");
        Assert.Equal(first.Id, second.Id);
        Assert.Matches("^app-[0-9a-f]{12}$", first.Id);
        Assert.Equal(ApplicationCatalog.IdFor(TestApps.TargetOf("Spotify")), first.Id);
        Assert.NotEqual(Unique("discord").Id, first.Id);
    }

    [Theory]
    [InlineData("spotify", "Spotify")]
    [InlineData("SPOTIFY", "Spotify")]
    [InlineData("  discord ", "Discord")]
    [InlineData("Spotify!", "Spotify")]
    [InlineData("google chrome", "Google Chrome")]
    [InlineData("notepad", "Notepad")]
    public void Exact_and_normalized_names_resolve_to_one_application(string query, string expected) =>
        Assert.Equal(expected, Unique(query).DisplayName);

    [Theory]
    [InlineData("vscode", "Visual Studio Code")]
    [InlineData("vs code", "Visual Studio Code")]
    [InlineData("code", "Visual Studio Code")]
    [InlineData("chrome", "Google Chrome")]
    [InlineData("ديسكورد", "Discord")]
    [InlineData("المفكرة", "Notepad")]
    [InlineData("الحاسبة", "Calculator")]
    public void Common_aliases_and_arabic_names_resolve(string query, string expected) =>
        Assert.Equal(expected, Unique(query).DisplayName);

    [Fact]
    public void An_ambiguous_query_returns_a_shortlist_and_never_guesses()
    {
        var ambiguous = Assert.IsType<AppResolution.Ambiguous>(Catalog().Resolve("visual studio"));
        Assert.Equal(["Visual Studio Code", "Visual Studio Code - Insiders"], ambiguous.Candidates.Select(c => c.DisplayName).ToArray());
        Assert.True(ambiguous.Candidates.Count <= ApplicationCatalog.MaxCandidates);
    }

    [Theory]
    [InlineData("nosuchapp")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("notepad && calc")]
    [InlineData("notepad; calc")]
    [InlineData("spotify --disable-gpu")]
    [InlineData("..\\..\\evil.exe")]
    [InlineData("\\\\server\\share\\x.exe")]
    [InlineData("shell:AppsFolder\\x")]
    [InlineData("spotify|calc")]
    public void Unknown_empty_and_path_or_command_looking_queries_resolve_to_nothing(string query) =>
        Assert.IsType<AppResolution.NotFound>(Catalog().Resolve(query));

    [Theory]
    [InlineData("powershell")]
    [InlineData("Windows PowerShell")]
    [InlineData("windows terminal")]
    [InlineData("python")]
    [InlineData("registry editor")]
    [InlineData("Admin Tool")]
    public void Shells_terminals_system_tools_and_elevated_apps_are_restricted(string query) =>
        Assert.IsType<AppResolution.Restricted>(Catalog().Resolve(query));

    [Fact]
    public void Restricted_applications_are_not_listed_searched_or_countable()
    {
        var catalog = Catalog();
        var all = catalog.Search(string.Empty, 100).Select(a => a.DisplayName).ToArray();
        Assert.DoesNotContain(all, n => n.Contains("PowerShell") || n.Contains("Terminal") || n.Contains("Python") || n.Contains("Registry") || n == "Admin Tool");
        Assert.Empty(catalog.Search("powershell", 10));
        Assert.Equal(all.Length, catalog.Count);
    }

    [Theory]
    [InlineData("Windows PowerShell")]
    [InlineData("Windows PowerShell ISE (x86)")]
    [InlineData("Developer PowerShell for VS 2022")]
    [InlineData("Command Prompt")]
    [InlineData("Windows Terminal")]
    [InlineData("Registry Editor")]
    [InlineData("Task Scheduler")]
    [InlineData("Local Security Policy")]
    [InlineData("Group Policy Editor")]
    [InlineData("Computer Management")]
    [InlineData("Disk Management")]
    [InlineData("Create and format hard disk partitions")]
    [InlineData("Services")]
    [InlineData("Git Bash")]
    [InlineData("Ubuntu")]
    [InlineData("Python 3.12 (64-bit)")]
    [InlineData("Anaconda Prompt")]
    public void The_restricted_classes_are_all_recognized_by_name(string name) => Assert.True(RestrictedApplications.IsRestricted(name, []));

    [Theory]
    [InlineData("Spotify")]
    [InlineData("Discord")]
    [InlineData("Notepad")]
    [InlineData("Google Chrome")]
    [InlineData("Visual Studio Code")]
    [InlineData("CapCut")]
    public void Ordinary_applications_are_not_restricted(string name) => Assert.False(RestrictedApplications.IsRestricted(name, []));

    [Fact]
    public void A_shell_executable_hint_makes_an_innocent_name_restricted()
    {
        Assert.True(RestrictedApplications.IsRestricted("My Console Tool", ["cmd"]));
        Assert.True(RestrictedApplications.IsRestricted("Helper", ["powershell"]));
        var catalog = new ApplicationCatalog([new FakeAppSource(TestApps.App("Totally Fine App", false, "cmd"))]);
        Assert.IsType<AppResolution.Restricted>(catalog.Resolve("totally fine app"));
    }

    [Fact]
    public void Refresh_rebuilds_the_catalog_and_a_failing_source_never_empties_it()
    {
        var apps = new List<RawApp> { TestApps.App("Spotify", false, "Spotify") };
        var catalog = new ApplicationCatalog([new MutableSource(apps), new ThrowingSource()]);
        Assert.IsType<AppResolution.Unique>(catalog.Resolve("spotify"));
        apps.Add(TestApps.App("CapCut", false, "CapCut"));
        catalog.Refresh();
        Assert.Equal("CapCut", Assert.IsType<AppResolution.Unique>(catalog.Resolve("capcut")).App.DisplayName);
    }

    private sealed class MutableSource(List<RawApp> apps) : IApplicationSource
    {
        public IReadOnlyList<RawApp> Discover() => [.. apps];
    }

    private sealed class ThrowingSource : IApplicationSource
    {
        public IReadOnlyList<RawApp> Discover() => throw new InvalidOperationException("source failed");
    }

    [Fact]
    public void Real_discovery_on_this_machine_keeps_its_invariants()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var real = new ApplicationCatalog([new WindowsApplicationSource()]);
        var listed = real.Search(string.Empty, int.MaxValue);
        Assert.All(listed, a =>
        {
            Assert.False(string.IsNullOrWhiteSpace(a.DisplayName));
            Assert.Matches("^app-[0-9a-f]{12}$", a.Id);
            Assert.False(a.Restricted);
            Assert.False(ApplicationNoise.IsNoise(a.DisplayName));
            Assert.False(RestrictedApplications.IsRestricted(a.DisplayName, a.ProcessHints));
        });
        Assert.Equal(listed.Count, listed.Select(a => a.Id).Distinct().Count());
        Assert.Equal(listed.Count, listed.Select(a => ApplicationCatalog.Normalize(a.DisplayName)).Distinct().Count());

        // Whatever is listed can be found again, and a shell is never launchable even when installed.
        foreach (var app in listed.Take(25))
        {
            Assert.IsNotType<AppResolution.Restricted>(real.Resolve(app.DisplayName));
        }

        Assert.IsNotType<AppResolution.Unique>(real.Resolve("powershell"));
        Assert.IsNotType<AppResolution.Unique>(real.Resolve("cmd"));
    }
}

public class ApplicationToolTests
{
    private static ToolRegistry Registry(IApplicationCatalog catalog, IReversibleActionExecutor? executor = null, params ProcessInfo[] processes) =>
        WindowsTools.CreateRegistry(new StatusStub(), executor ?? new FakeExecutor(), new RecordingProcesses(processes), 999, catalog);

    private static async Task<(ToolResult Result, ToolValidation.Valid Valid)> Run(ToolRegistry registry, string tool, string json)
    {
        var valid = Assert.IsType<ToolValidation.Valid>(registry.Validate(new ToolCall("1", tool, json)));
        return (await valid.Tool.Execute(valid.Arguments, default), valid);
    }

    [Fact]
    public async Task find_applications_returns_bounded_results_with_opaque_ids_and_no_paths()
    {
        var many = Enumerable.Range(0, 40).Select(i => TestApps.App($"Zeta Tool {i:00}", false, $"zeta{i:00}")).ToArray();
        var registry = Registry(TestApps.Create(many), null, new ProcessInfo("Spotify", 10, 1, 1));
        var (result, _) = await Run(registry, "find_applications", "{\"query\":\"zeta\"}");
        using var json = JsonDocument.Parse(result.Content);
        Assert.Equal(WindowsTools.MaxApplicationResults, json.RootElement.GetProperty("count").GetInt32());
        Assert.DoesNotContain("shell:", result.Content);
        Assert.DoesNotContain("AppsFolder", result.Content);

        var (spotify, _) = await Run(registry, "find_applications", "{\"query\":\"spotify\"}");
        using var s = JsonDocument.Parse(spotify.Content);
        var app = s.RootElement.GetProperty("applications")[0];
        Assert.Equal("Spotify", app.GetProperty("name").GetString());
        Assert.Matches("^app-[0-9a-f]{12}$", app.GetProperty("id").GetString()!);
        Assert.True(app.GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task list_installed_applications_is_bounded_and_points_to_the_query_tool()
    {
        var many = Enumerable.Range(0, 80).Select(i => TestApps.App($"Bulk App {i:00}", false, $"bulk{i:00}")).ToArray();
        var registry = Registry(TestApps.Create(many));
        var (result, _) = await Run(registry, "list_installed_applications", "{}");
        using var json = JsonDocument.Parse(result.Content);
        Assert.True(json.RootElement.GetProperty("total").GetInt32() >= 80);
        Assert.Equal(WindowsTools.MaxListedApplications, json.RootElement.GetProperty("shown").GetInt32());
        Assert.Contains("find_applications", json.RootElement.GetProperty("note").GetString());
        Assert.True(result.Content.Length < ToolRegistry.MaxResultCharacters);

        var (filtered, _) = await Run(registry, "list_installed_applications", "{\"filter\":\"bulk app 07\"}");
        Assert.Contains("Bulk App 07", filtered.Content);
    }

    [Fact]
    public async Task is_application_running_uses_the_catalog_process_mapping_and_hides_pids_and_command_lines()
    {
        var registry = Registry(
            TestApps.Create(), null,
            new ProcessInfo("Spotify", 10, 1, 1), new ProcessInfo("Spotify", 11, 1, 1, 10), new ProcessInfo("Spotify", 12, 1, 1, 10));
        var (running, _) = await Run(registry, "is_application_running", "{\"name\":\"spotify\"}");
        using var json = JsonDocument.Parse(running.Content);
        Assert.True(json.RootElement.GetProperty("running").GetBoolean());
        Assert.Equal("Spotify", json.RootElement.GetProperty("application").GetString());
        Assert.Equal(3, json.RootElement.GetProperty("processes").GetInt32());
        Assert.DoesNotContain("pid", running.Content, StringComparison.OrdinalIgnoreCase);

        var (idle, _) = await Run(registry, "is_application_running", "{\"name\":\"discord\"}");
        Assert.False(JsonDocument.Parse(idle.Content).RootElement.GetProperty("running").GetBoolean());

        Assert.False((await Run(registry, "is_application_running", "{\"name\":\"visual studio\"}")).Result.Success);
        Assert.False((await Run(registry, "is_application_running", "{\"name\":\"powershell\"}")).Result.Success);
        Assert.False((await Run(registry, "is_application_running", "{\"name\":\"nosuchapp\"}")).Result.Success);
    }

    [Theory]
    [InlineData("visual studio", "Several applications match")]
    [InlineData("nosuchapp", "No installed application")]
    [InlineData("powershell", "shell, terminal or system-management")]
    [InlineData("C:\\\\Windows\\\\System32\\\\cmd.exe", "No installed application")]
    public async Task open_application_refuses_ambiguous_unknown_and_restricted_requests_before_executing(string name, string expected)
    {
        var executor = new FakeExecutor();
        var registry = Registry(TestApps.Create(), executor);
        var valid = Assert.IsType<ToolValidation.Valid>(registry.Validate(new ToolCall("1", "open_application", JsonSerializer.Serialize(new { name }))));
        var refusal = await valid.Tool.Precheck!(valid.Arguments, default);
        Assert.NotNull(refusal);
        Assert.False(refusal!.Success);
        Assert.Contains(expected, refusal.Content);
        Assert.Empty(executor.Calls);
    }

    [Fact]
    public void The_model_has_no_parameter_for_a_path_command_or_arguments()
    {
        var registry = Registry(TestApps.Create());
        var open = registry.Tools.Single(t => t.Name == "open_application");
        Assert.Equal(["name"], open.Parameters.Select(p => p.Name).ToArray());
        Assert.Equal(ToolSafety.LowRiskAction, open.Safety);
        Assert.False(registry.Validate(new ToolCall("1", "open_application", "{\"name\":\"spotify\",\"arguments\":\"--x\"}")) is ToolValidation.Valid);
        Assert.False(registry.Validate(new ToolCall("1", "open_application", "{\"name\":\"spotify\",\"path\":\"C:\\\\x.exe\"}")) is ToolValidation.Valid);
    }
}

public class DeviceControlProtectedPathTests
{
    private static LlmResponse Call(string tool, string args) => new(null, [new ToolCall("c1", tool, args)], "t/model");

    private static LlmResponse Say(string text) => new(text, [], "t/model");

    private static OperationAttemptId Attempt => OperationAttemptId.Create("att-1");

    private static CapabilityPolicyRequest PolicyRequest(TaskId task, LocalCapabilityInvocation invocation) =>
        new(task, OperationId.Create("op-1"), Attempt, invocation, ActorIdentity.ForAgent(AgentId.Create("jarvis")), PrincipalId.Create("owner-local"), EvidenceReference.Create("intent"));

    [Fact]
    public async Task Opening_an_ordinary_discovered_app_needs_no_approval_and_still_uses_the_whole_protected_path()
    {
        using var h = new Harness();
        var gate = new AutoGate(false);
        var brain = new BrainService(new ScriptLlm(Call("open_application", "{\"name\":\"Spotify\"}"), Say("opened")), h.Registry, gate);
        var reply = await brain.RespondAsync("افتح Spotify");

        Assert.Equal("opened", reply.Text);
        Assert.Equal(0, gate.Asked);
        Assert.Equal([TestApps.TargetOf("Spotify")], h.Processes.Started);

        // One Task, one Operation, one durable audit intent then completion, a closed Task: the same Application path as any action.
        Assert.Single(h.Scalars("SELECT id FROM tasks"));
        Assert.Single(h.Scalars("SELECT id FROM operations"));
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal(["completed"], h.Scalars("SELECT state FROM executions"));
        var audit = h.AuditLines.Select(l => JsonDocument.Parse(l).RootElement).ToArray();
        Assert.Equal(["intent", "completion"], audit.Select(a => a.GetProperty("record").GetString()!).ToArray());
        Assert.Equal("OpenInstalledApplication", audit[0].GetProperty("capability").GetString());
        Assert.Equal("Executed", audit[1].GetProperty("outcome").GetString());
        var toolText = brain.History.Last(m => m.Role == ChatRole.Tool).Content!;
        Assert.Contains("Spotify", toolText);
        Assert.DoesNotContain("shell:", toolText);
    }

    [Fact]
    public async Task Restricted_and_unknown_applications_never_start_anything_or_create_a_task()
    {
        using var h = new Harness();
        foreach (var name in new[] { "powershell", "cmd", "Windows Terminal", "Registry Editor", "Python", "Admin Tool", "nosuchapp" })
        {
            await new BrainService(new ScriptLlm(Call("open_application", $"{{\"name\":\"{name}\"}}"), Say("x")), h.Registry, new AutoGate(true)).RespondAsync("open it");
        }

        Assert.Empty(h.Processes.Started);
        Assert.Empty(h.AuditLines);
        Assert.Empty(h.Scalars("SELECT id FROM tasks"));
    }

    [Fact]
    public async Task An_ambiguous_open_executes_nothing_and_asks_the_brain_to_ask_the_owner()
    {
        using var h = new Harness();
        var brain = new BrainService(new ScriptLlm(Call("open_application", "{\"name\":\"visual studio\"}"), Say("which one?")), h.Registry, new AutoGate(true));
        await brain.RespondAsync("open visual studio");
        Assert.Empty(h.Processes.Started);
        var toolText = brain.History.Last(m => m.Role == ChatRole.Tool).Content!;
        Assert.Contains("Visual Studio Code - Insiders", toolText);
        Assert.Contains("Ask the owner", toolText);
    }

    [Fact]
    public void A_policy_grant_cannot_authorize_a_capability_that_needs_the_owner_and_the_reverse()
    {
        var ledger = new OwnerApprovalLedger();
        var task = TaskId.Create("t-1");
        var close = LocalCapabilityInvocation.From(LocalCapabilityKind.TerminateProcess, "spotify")!;
        var open = LocalCapabilityInvocation.From(LocalCapabilityKind.OpenInstalledApplication, TestApps.IdOf("Spotify"), TestApps.Catalog)!;
        Assert.Throws<InvalidOperationException>(() => ledger.IssuePolicyGrant(task, close));
        Assert.Throws<InvalidOperationException>(() => ledger.Issue(task, open));

        ledger.IssuePolicyGrant(task, open);
        Assert.StartsWith("policy-grant:", ledger.PendingApprovalFor(task)!.Value);
        var authorization = ledger.TryAuthorize(task, open)!;
        Assert.StartsWith("policy-authorization:", authorization.Value);
        Assert.True(ledger.Verify(authorization, task, open));
        Assert.Null(ledger.TryAuthorize(task, open));

        var other = TaskId.Create("t-2");
        ledger.Issue(other, close);
        Assert.StartsWith("owner-approval:", ledger.PendingApprovalFor(other)!.Value);
        Assert.StartsWith("owner-authorization:", ledger.TryAuthorize(other, close)!.Value);
    }

    [Fact]
    public async Task Policy_and_the_runtime_each_recheck_the_catalog_and_refuse_an_application_that_became_restricted()
    {
        // The same launch target, but this catalog now classifies the application as a shell.
        var restrictedNow = new ApplicationCatalog([new FakeAppSource(new RawApp("Windows PowerShell", TestApps.TargetOf("Spotify"), "Test", null, ["powershell"], false))]);
        var open = LocalCapabilityInvocation.From(LocalCapabilityKind.OpenInstalledApplication, TestApps.IdOf("Spotify"), TestApps.Catalog)!;
        Assert.True(restrictedNow.ById(open.Name)!.Restricted);

        var ledger = new OwnerApprovalLedger();
        var task = TaskId.Create("t-1");
        ledger.IssuePolicyGrant(task, open);
        Assert.IsType<CapabilityPolicyDecision.Deny>(await new LocalOwnerPolicy(ledger, restrictedNow).DecideAsync(PolicyRequest(task, open)));

        // A grant that was authorized under the old classification still cannot make the runtime launch it.
        var allowed = Assert.IsType<CapabilityPolicyDecision.Allow>(await new LocalOwnerPolicy(ledger, TestApps.Catalog).DecideAsync(PolicyRequest(task, open)));
        using var dir = new TempDir();
        var processes = new RecordingProcesses();
        var runtime = new LocalCapabilityRuntime(processes, new ExecutionJournal(new SqliteDatabase(Path.Combine(dir.Path, "j.db"))), ledger, 999, restrictedNow);
        var outcome = Assert.IsType<CapabilityExecutionResult.Outcome>(await runtime.ExecuteAsync(new CapabilityExecutionRequest(
            task, OperationId.Create("op-1"), Attempt, open, ActorIdentity.ForAgent(AgentId.Create("jarvis")), PrincipalId.Create("owner-local"),
            allowed.Authorization, EvidenceReference.Create("intent"))));
        Assert.Same(Jarvis.Core.Failure.FailureClass.PolicyFailure, outcome.Result.Classification);
        Assert.Empty(processes.Started);
    }

    private sealed class TempDir : IDisposable
    {
        public readonly string Path = Directory.CreateTempSubdirectory("jarvis-app-").FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Closing_an_application_always_needs_approval_and_a_denial_has_zero_effect()
    {
        var processes = new RecordingProcesses(new ProcessInfo("Spotify", 10, 1, 1), new ProcessInfo("Spotify", 11, 1, 1, 10));
        using var h = new Harness(processes);
        var brain = h.Brain(false, Call("terminate_process", "{\"name\":\"Spotify\"}"), Say("ok"));
        await brain.RespondAsync("سكر Spotify");

        Assert.Empty(h.Processes.Terminated);
        Assert.Empty(h.AuditLines);
        Assert.Empty(h.Scalars("SELECT id FROM tasks"));
        Assert.Contains("denied", brain.History.Last(m => m.Role == ChatRole.Tool).Content!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_approved_close_finds_the_main_process_and_closes_its_helpers_through_the_protected_path()
    {
        var processes = new RecordingProcesses(
            new ProcessInfo("Spotify", 10, 1, 1, 4), new ProcessInfo("Spotify", 11, 1, 1, 10), new ProcessInfo("Spotify", 12, 1, 1, 10), new ProcessInfo("Discord", 20, 1, 1, 4));
        using var h = new Harness(processes);
        var gate = new AutoGate(true);
        var brain = new BrainService(new ScriptLlm(Call("terminate_process", "{\"name\":\"spotify\"}"), Say("closed")), h.Registry, gate);
        await brain.RespondAsync("سكر Spotify");

        Assert.Equal(1, gate.Asked);
        Assert.Equal([10, 11, 12], h.Processes.Terminated);
        Assert.DoesNotContain(20, h.Processes.Terminated);
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal(["intent", "completion"], h.AuditLines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("record").GetString()!).ToArray());
    }

    [Theory]
    [InlineData("visual studio", "Several applications match")]
    [InlineData("powershell", "protected")]
    [InlineData("explorer", "protected")]
    [InlineData("dotnet", "protected")]
    [InlineData("jarvis", "protected")]
    [InlineData("Discord", "not running")]
    public async Task Unsafe_ambiguous_or_missing_close_requests_are_refused_before_any_approval_is_asked(string name, string expected)
    {
        var processes = new RecordingProcesses(new ProcessInfo("explorer", 1, 1, 1), new ProcessInfo("Code", 30, 1, 1), new ProcessInfo("Code - Insiders", 31, 1, 1));
        using var h = new Harness(processes);
        var gate = new AutoGate(true);
        var brain = new BrainService(new ScriptLlm(Call("terminate_process", $"{{\"name\":\"{name}\"}}"), Say("x")), h.Registry, gate);
        await brain.RespondAsync("close it");

        Assert.Equal(0, gate.Asked);
        Assert.Empty(h.Processes.Terminated);
        Assert.Empty(h.AuditLines);
        Assert.Contains(expected, brain.History.Last(m => m.Role == ChatRole.Tool).Content!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Several_separate_instances_and_own_or_service_processes_are_never_closed()
    {
        var catalog = TestApps.Catalog;
        var separate = TerminationGuard.Check("spotify", [new ProcessInfo("Spotify", 10, 1, 1, 4), new ProcessInfo("Spotify", 20, 1, 1, 5)], 999, catalog);
        Assert.Empty(separate.Targets);
        Assert.Contains("2 separate running instances", separate.Refusal!.Content);

        var own = TerminationGuard.Check("spotify", [new ProcessInfo("Spotify", 999, 1, 1, 4)], 999, catalog);
        Assert.Contains("itself", own.Refusal!.Content);

        var service = TerminationGuard.Check("spotify", [new ProcessInfo("Spotify", 10, 1, 0, 4)], 999, catalog);
        Assert.Contains("system service", service.Refusal!.Content);

        var tree = TerminationGuard.Check("spotify", [new ProcessInfo("Spotify", 12, 1, 1, 10), new ProcessInfo("Spotify", 10, 1, 1, 4), new ProcessInfo("Spotify", 11, 1, 1, 10)], 999, catalog);
        Assert.Null(tree.Refusal);
        Assert.Equal(10, tree.Target!.Pid);
        Assert.Equal([10, 12, 11], tree.Targets.Select(p => p.Pid).ToArray());
    }

    [Fact]
    public async Task A_replayed_open_attempt_never_starts_the_application_twice()
    {
        using var h = new Harness();
        await new BrainService(new ScriptLlm(Call("open_application", "{\"name\":\"Spotify\"}"), Say("x")), h.Registry, new AutoGate(false)).RespondAsync("open");
        var attempt = h.Scalars("SELECT attempt_id FROM executions").Single();
        Assert.Single(h.Processes.Started);

        // The execution journal is keyed by the attempt: presenting that attempt again returns the record and starts nothing.
        var journal = new ExecutionJournal(h.Database);
        Assert.False(journal.TryBegin(OperationAttemptId.Create(attempt), TaskId.Create("t"), OperationId.Create("o"), 1));
        Assert.Single(h.Processes.Started);
    }
}
