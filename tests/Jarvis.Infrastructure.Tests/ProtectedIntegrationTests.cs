using System.Diagnostics;
using System.Text.Json;
using Jarvis.Application.Events;
using Jarvis.Application.OperationWorkflows;
using Jarvis.Application.TaskWorkflows;
using Jarvis.Application.Ports;
using Jarvis.Brain;
using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Platform;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

internal sealed class RecordingProcesses(params ProcessInfo[] initial) : IProcessOperations
{
    public readonly List<ProcessInfo> Processes = [.. initial];
    public readonly List<string> Started = [];
    public readonly List<int> Terminated = [];
    public Action? OnStart;
    public Func<int, bool>? OnTerminate;

    public IReadOnlyList<ProcessInfo> Snapshot() => [.. Processes];

    public void Start(string executablePath)
    {
        Started.Add(executablePath);
        OnStart?.Invoke();
    }

    public bool Terminate(int pid)
    {
        Terminated.Add(pid);
        return OnTerminate?.Invoke(pid) ?? true;
    }
}

internal sealed class StatusStub : ISystemStatusProvider
{
    public SystemStatus Read() => SystemStatus.Create("PC", "Windows", 4, 8_000, 2_000, TimeSpan.FromHours(1), []);
}

internal sealed class Harness : IDisposable
{
    public readonly string Directory;
    private readonly bool _owns;
    public readonly RecordingProcesses Processes;
    public readonly LocalRuntime Runtime;
    public readonly ToolRegistry Registry;
    public readonly Jarvis.Infrastructure.Desktop.DesktopControl Desktop;

    public Harness(RecordingProcesses? processes = null, Action<string>? beforeCreate = null, string? existingDirectory = null, Jarvis.Infrastructure.Desktop.DesktopControl? desktop = null, Jarvis.Infrastructure.SystemControl.ISystemBackend? system = null, Jarvis.Infrastructure.Computer.ComputerControl? computer = null, Jarvis.Infrastructure.Control.ControlSuite? control = null)
    {
        _owns = existingDirectory is null;
        Directory = existingDirectory ?? System.IO.Directory.CreateTempSubdirectory("jarvis-it-").FullName;
        beforeCreate?.Invoke(Directory);
        Processes = processes ?? new RecordingProcesses();
        var catalog = TestApps.Create();
        Desktop = desktop ?? new Jarvis.Infrastructure.Desktop.DesktopControl(new FakeWindowSystem(), new FakeUi(), Processes, catalog, 999, TimeProvider.System, TimeSpan.Zero, TimeSpan.Zero);
        Runtime = LocalRuntime.Create(Directory, Processes, ownProcessId: 999, applications: catalog, desktop: Desktop, system: system, computer: computer, control: control);
        Registry = WindowsTools.CreateRegistry(new StatusStub(), Runtime.Executor, Processes, 999, Runtime.Catalog, Desktop, system, computer, Runtime.Control);
    }

    public SqliteDatabase Database => new(Runtime.DatabasePath);

    public string[] AuditLines => File.Exists(Runtime.AuditPath) ? File.ReadAllLines(Runtime.AuditPath) : [];

    public string[] EventLines => File.Exists(Runtime.EventsPath) ? File.ReadAllLines(Runtime.EventsPath) : [];

    public List<string> Scalars(string sql)
    {
        using var connection = Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public BrainService Brain(bool approve, params LlmResponse[] script) =>
        new(new ScriptLlm(script), Registry, new AutoGate(approve));

    public void Dispose()
    {
        if (!_owns)
        {
            return;
        }

        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

internal sealed class ScriptLlm(params LlmResponse[] script) : ILlmClient
{
    private int _next;

    public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default) =>
        Task.FromResult(SelectorStub.IsSelector(messages) ? SelectorStub.Answer : script[Math.Min(_next++, script.Length - 1)]);
}

internal sealed class AutoGate(bool approve) : IApprovalGate
{
    public int Asked;

    public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
    {
        Asked++;
        return Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, approve));
    }
}

public class ProtectedBrainActionTests
{
    private static LlmResponse ToolCall(string name, string args) => new(null, [new ToolCall("c1", name, args)], "t/model");

    private static LlmResponse Say(string text) => new(text, [], "t/model");

    private static string LastTool(BrainService brain) => brain.History.Last(m => m.Role == ChatRole.Tool).Content!;

    [Fact]
    public async Task A_denied_approval_means_no_protected_execution_and_no_effect_at_all()
    {
        using var h = new Harness(new RecordingProcesses(new ProcessInfo("notepad", 4242, 1, 1)));
        var brain = h.Brain(false, ToolCall("terminate_process", "{\"name\":\"notepad\"}"), Say("ok"));
        await brain.RespondAsync("close notepad");

        Assert.Empty(h.Processes.Terminated);
        Assert.Empty(h.AuditLines);
        Assert.Empty(h.EventLines);
        Assert.Empty(h.Scalars("SELECT id FROM tasks"));
        Assert.Contains("denied", LastTool(brain), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_open_needs_no_tap_but_goes_through_policy_audit_and_the_runtime_and_is_recorded()
    {
        using var h = new Harness();
        var gate = new AutoGate(false);
        var brain = new BrainService(new ScriptLlm(ToolCall("open_application", "{\"name\":\"Notepad\"}"), Say("opened")), h.Registry, gate);
        var reply = await brain.RespondAsync("open notepad");

        // No approval was asked (and a denying gate would not have mattered); the effect happened once, from the trusted catalog target only.
        Assert.Equal(0, gate.Asked);
        Assert.Equal([TestApps.TargetOf("Notepad")], h.Processes.Started);
        Assert.Contains("success", LastTool(brain));
        Assert.Equal("opened", reply.Text);

        // Durable audit: Intent first, then Completion, correlated.
        var audit = h.AuditLines.Select(l => JsonDocument.Parse(l).RootElement).ToArray();
        Assert.Equal(["intent", "completion"], audit.Select(a => a.GetProperty("record").GetString()!).ToArray());
        Assert.Equal(audit[0].GetProperty("ref").GetString(), audit[1].GetProperty("intent").GetString());
        Assert.Equal(audit[0].GetProperty("attemptId").GetString(), audit[1].GetProperty("attemptId").GetString());
        Assert.Equal("OpenInstalledApplication", audit[0].GetProperty("capability").GetString());
        Assert.Equal("Executed", audit[1].GetProperty("outcome").GetString());
        Assert.Equal("SUCCESS", audit[1].GetProperty("result").GetString());

        // The Application recorded the work: the one-action Task is closed (no attempt, no executor), plus a completed Operation attempt.
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal(["none|none"], h.Scalars("SELECT COALESCE(json_extract(json, '$.activeAttempt'), 'none') || '|' || COALESCE(json_extract(json, '$.executor'), 'none') FROM tasks"));
        Assert.Equal(["1"], h.Scalars("SELECT json_array_length(json, '$.ended') FROM tasks"));
        Assert.Contains("SUCCEEDED", LastTool(brain));
        var operation = SnapshotJson.OperationFromJson(h.Scalars("SELECT json FROM operations").Single());
        Assert.Single(operation.CompletedAttempts);
        Assert.Null(operation.ActiveAttempt);
        Assert.Equal(["completed"], h.Scalars("SELECT state FROM executions"));
        Assert.Equal(["OpenInstalledApplication"], h.Scalars("SELECT kind FROM invocations"));
        Assert.Equal([TestApps.IdOf("Notepad")], h.Scalars("SELECT name FROM invocations"));
        Assert.NotEmpty(h.EventLines);
        var changed = h.EventLines.Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("contractType").GetString() == "core.task.state-changed").Select(e => e.GetProperty("payload").GetProperty("To").GetProperty("Name").GetString()).ToArray();
        Assert.Equal("SUCCEEDED", changed[^1]);
        Assert.Single(h.Scalars("SELECT attempt_id FROM executions"));
    }

    [Fact]
    public async Task An_approved_terminate_goes_through_the_same_protected_path()
    {
        var processes = new RecordingProcesses(new ProcessInfo("notepad", 4242, 1_000_000, 1));
        using var h = new Harness(processes);
        var brain = h.Brain(true, ToolCall("terminate_process", "{\"name\":\"notepad\"}"), Say("closed"));
        await brain.RespondAsync("close notepad");

        Assert.Equal([4242], h.Processes.Terminated);
        var audit = h.AuditLines.Select(l => JsonDocument.Parse(l).RootElement).ToArray();
        Assert.Equal("TerminateProcess", audit[0].GetProperty("capability").GetString());
        Assert.Equal("notepad", audit[0].GetProperty("target").GetString());
        Assert.Equal(["intent", "completion"], audit.Select(a => a.GetProperty("record").GetString()!).ToArray());
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal(["none|none"], h.Scalars("SELECT COALESCE(json_extract(json, '$.activeAttempt'), 'none') || '|' || COALESCE(json_extract(json, '$.executor'), 'none') FROM tasks"));
    }

    [Fact]
    public async Task Unsafe_terminate_requests_never_reach_the_protected_path()
    {
        var processes = new RecordingProcesses(new ProcessInfo("lsass", 600, 1, 1), new ProcessInfo("twice", 1, 1, 1), new ProcessInfo("twice", 2, 1, 1));
        using var h = new Harness(processes);
        foreach (var target in new[] { "lsass", "twice", "ghost", "999", "dotnet" })
        {
            var brain = h.Brain(true, ToolCall("terminate_process", $"{{\"name\":\"{target}\"}}"), Say("x"));
            await brain.RespondAsync("close it");
        }

        Assert.Empty(h.Processes.Terminated);
        Assert.Empty(h.AuditLines);
        Assert.Empty(h.Scalars("SELECT id FROM tasks"));
    }

    [Fact]
    public async Task Unknown_restricted_and_path_or_argument_requests_never_reach_the_protected_path()
    {
        using var h = new Harness();
        foreach (var name in new[] { "nosuchapp", "C:\\\\Windows\\\\System32\\\\cmd.exe", "notepad && calc", "spotify --disable-gpu", "powershell", "Windows Terminal", "Admin Tool", "Python" })
        {
            await h.Brain(true, ToolCall("open_application", $"{{\"name\":\"{name}\"}}"), Say("x")).RespondAsync("open it");
        }

        Assert.Empty(h.Processes.Started);
        Assert.Empty(h.AuditLines);
    }

    [Fact]
    public async Task A_different_application_is_a_new_logical_operation_with_its_own_task()
    {
        using var h = new Harness();
        var gate = new AutoGate(true);
        var brain = new BrainService(
            new ScriptLlm(ToolCall("open_application", "{\"name\":\"notepad\"}"), ToolCall("open_application", "{\"name\":\"calculator\"}"), Say("done")),
            h.Registry,
            gate);
        await brain.RespondAsync("open both");
        Assert.Equal(0, gate.Asked);
        Assert.Equal(2, h.Processes.Started.Count);
        Assert.Equal(2, h.Scalars("SELECT operation_id FROM invocations").Count);
        Assert.Equal(2, h.Scalars("SELECT id FROM tasks").Count);
        Assert.Equal(2, h.Scalars("SELECT attempt_id FROM executions").Count);
        Assert.Equal(new[] { TestApps.IdOf("Calculator"), TestApps.IdOf("Notepad") }.Order().ToArray(), h.Scalars("SELECT name FROM invocations").Order().ToArray());
    }

    [Fact]
    public async Task Without_a_durable_audit_intent_nothing_happens()
    {
        using var h = new Harness(beforeCreate: dir => System.IO.Directory.CreateDirectory(Path.Combine(dir, "audit.jsonl")));
        var brain = h.Brain(true, ToolCall("open_application", "{\"name\":\"notepad\"}"), Say("x"));
        await brain.RespondAsync("open");
        Assert.Empty(h.Processes.Started);
        Assert.Contains("audit trail is unavailable", LastTool(brain));
        Assert.Empty(h.Scalars("SELECT attempt_id FROM executions"));
    }

    [Fact]
    public async Task A_runtime_fault_after_the_effect_began_becomes_unknown_outcome_and_waiting_with_no_retry()
    {
        var processes = new RecordingProcesses(new ProcessInfo("notepad", 4242, 1, 1)) { OnTerminate = _ => throw new IOException("boom") };
        using var h = new Harness(processes);
        var brain = h.Brain(true, ToolCall("terminate_process", "{\"name\":\"notepad\"}"), Say("unsure"));
        await brain.RespondAsync("close notepad");

        Assert.Contains("UNKNOWN", LastTool(brain));
        Assert.Equal([4242], h.Processes.Terminated);
        Assert.Equal(["WAITING"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        Assert.Equal(["OUTCOME_RECONCILIATION"], h.Scalars("SELECT json_extract(json, '$.waitReason') FROM tasks").Select(x => x).ToArray());
        Assert.True(SnapshotJson.OperationFromJson(h.Scalars("SELECT json FROM operations").Single()).HasUnresolvedUnknownOutcome);
        var outcomes = h.AuditLines.Select(l => JsonDocument.Parse(l).RootElement).Where(a => a.GetProperty("record").GetString() == "completion")
            .Select(a => a.GetProperty("outcome").GetString()!).ToArray();
        Assert.Equal(["RuntimeFaultedEffectUncertain"], outcomes);
        Assert.Equal(["started"], h.Scalars("SELECT state FROM executions"));
        Assert.Equal(["none|none"], h.Scalars("SELECT COALESCE(json_extract(json, '$.activeAttempt'), 'none') || '|' || COALESCE(json_extract(json, '$.executor'), 'none') FROM tasks"));
        Assert.Equal(0, h.EventLines.Count(l => JsonDocument.Parse(l).RootElement.GetProperty("payload").TryGetProperty("To", out var to) && to.GetProperty("Name").GetString() == "SUCCEEDED"));
    }

    [Fact]
    public async Task A_persistence_conflict_after_the_effect_does_not_repeat_it_and_the_result_stays_recoverable()
    {
        using var h = new Harness();
        // While the effect runs, something else changes the Task, so the later completion write conflicts.
        h.Processes.OnStart = () =>
        {
            using var connection = h.Database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE tasks SET revision = revision + 1";
            command.ExecuteNonQuery();
        };
        var brain = h.Brain(true, ToolCall("open_application", "{\"name\":\"notepad\"}"), Say("x"));
        await brain.RespondAsync("open");

        Assert.Single(h.Processes.Started);
        Assert.Contains("pending", LastTool(brain));
        Assert.Equal(["completed"], h.Scalars("SELECT state FROM executions"));
        var stillActive = SnapshotJson.OperationFromJson(h.Scalars("SELECT json FROM operations").Single());
        Assert.NotNull(stillActive.ActiveAttempt);

        // Recovery through the result port, with the Task revision read fresh; the effect is not repeated.
        var ids = new GuidIdentityGenerator();
        var events = new EventPublicationCoordinator(ids, new JsonFactPayloadMaterializer(), new JsonlEventLog(h.Runtime.EventsPath));
        var completion = new OperationCompletionService(
            h.Runtime.Store, h.Runtime.Store, h.Runtime.ResultPort, h.Runtime.Store, new SystemClock(), ids, events, EnvironmentReference.Create("local"));
        var recovered = await completion.CompleteActiveAttemptAsync(
            new CompleteActiveOperationAttemptRequest(stillActive.Id, ActorIdentity.ForAgent(AgentId.Create("jarvis")), PrincipalId.Create("owner-local")));
        Assert.IsType<OperationWorkflowResult.Completed>(recovered);
        Assert.Single(h.Processes.Started);

        // The Task was not closed while completion was pending; now that the result is applied it can be, still without a second effect.
        Assert.Equal(["RUNNING"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
        var closure = new TaskClosureService(h.Runtime.Store, h.Runtime.Store, h.Runtime.ResultPort, new SystemClock(), ids, events, EnvironmentReference.Create("local"));
        var closed = Assert.IsType<TaskLifecycleResult.Closed>(await closure.CloseAsync(
            new CloseTaskForOperationRequest(stillActive.Id, ActorIdentity.ForAgent(AgentId.Create("jarvis")), PrincipalId.Create("owner-local"))));
        Assert.Same(TaskState.Succeeded, closed.Task.State);
        Assert.Single(h.Processes.Started);
        Assert.Equal(["SUCCEEDED"], h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));
    }

    [Fact]
    public async Task Persisted_state_survives_a_restart_and_audit_records_are_readable_and_clean()
    {
        string directory;
        string intentRef;
        using (var first = new Harness())
        {
            directory = first.Directory;
            await first.Brain(true, ToolCall("open_application", "{\"name\":\"notepad\"}"), Say("ok")).RespondAsync("open");
            intentRef = JsonDocument.Parse(first.AuditLines[0]).RootElement.GetProperty("ref").GetString()!;

            // "Restart": a brand-new runtime over the same data.
            var reopened = LocalRuntime.Create(directory, new RecordingProcesses(), 999, TestApps.Create());
            var db = new SqliteDatabase(reopened.DatabasePath);
            using var connection = db.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id FROM tasks";
            var taskId = TaskId.Create((string)command.ExecuteScalar()!);
            var loaded = Assert.IsType<TaskLoaded>(await reopened.Store.LoadAsync(taskId));
            Assert.Same(TaskState.Succeeded, loaded.Snapshot.State);
            Assert.Null(loaded.Snapshot.ActiveAttempt);
            Assert.Null(loaded.Snapshot.Executor);
            Assert.Single(loaded.Snapshot.EndedAttempts);
            Assert.Single(reopened.Store.OperationsOf(taskId));
            Assert.Equal(first.AuditLines, File.ReadAllLines(reopened.AuditPath));
            Assert.All(File.ReadAllLines(reopened.AuditPath), line => JsonDocument.Parse(line).Dispose());
            Assert.Contains(intentRef, File.ReadAllText(reopened.AuditPath));

            var text = File.ReadAllText(reopened.AuditPath) + File.ReadAllText(reopened.EventsPath);
            Assert.DoesNotContain("OPENROUTER", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("sk-or", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("prompt", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_durable_audit_intent_exists_before_the_windows_effect_and_completion_follows_it()
    {
        using var h = new Harness();
        string[] atEffect = [];
        h.Processes.OnStart = () => atEffect = h.AuditLines;
        await h.Brain(true, ToolCall("open_application", "{\"name\":\"notepad\"}"), Say("x")).RespondAsync("open");

        Assert.Single(atEffect);
        Assert.Equal("intent", JsonDocument.Parse(atEffect[0]).RootElement.GetProperty("record").GetString());
        Assert.Equal(2, h.AuditLines.Length);
        Assert.Equal("completion", JsonDocument.Parse(h.AuditLines[1]).RootElement.GetProperty("record").GetString());
    }

    [Fact]
    public async Task A_failed_audit_completion_after_the_effect_is_reported_and_never_erases_the_executed_outcome()
    {
        using var h = new Harness();
        FileStream? lockOnAudit = null;
        h.Processes.OnStart = () => lockOnAudit = new FileStream(h.Runtime.AuditPath, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            var brain = h.Brain(true, ToolCall("open_application", "{\"name\":\"notepad\"}"), Say("x"));
            await brain.RespondAsync("open");

            Assert.Single(h.Processes.Started);
            Assert.Contains("success", LastTool(brain));
            Assert.Contains("GapUnrecorded", LastTool(brain));
            var operation = SnapshotJson.OperationFromJson(h.Scalars("SELECT json FROM operations").Single());
            Assert.Single(operation.CompletedAttempts);
        }
        finally
        {
            lockOnAudit?.Dispose();
        }
    }

    [Fact]
    public async Task A_closing_call_that_never_passed_the_approval_gate_cannot_execute_anything()
    {
        using var h = new Harness(new RecordingProcesses(new ProcessInfo("notepad", 4242, 1, 1)));
        var unapproved = ((ToolValidation.Valid)h.Registry.Validate(new ToolCall("1", "terminate_process", "{\"name\":\"notepad\"}"))).Arguments;
        Assert.Null(unapproved.ApprovalFingerprint);
        var result = await h.Runtime.Executor.ExecuteAsync("terminate_process", unapproved);
        Assert.False(result.Success);
        Assert.Empty(h.Processes.Terminated);
        Assert.Empty(h.AuditLines);

        // Opening is the low-risk class and needs no approval, but only for a launchable catalog application: a restricted one is refused.
        var shell = ((ToolValidation.Valid)h.Registry.Validate(new ToolCall("2", "open_application", "{\"name\":\"Windows PowerShell\"}"))).Arguments;
        var refused = await h.Runtime.Executor.ExecuteAsync("open_application", shell);
        Assert.False(refused.Success);
        Assert.Empty(h.Processes.Started);
        Assert.Empty(h.AuditLines);
    }
}

public class TaskClosureIntegrationTests
{
    private sealed class ConflictingTasks(ITaskRepository inner) : ITaskRepository
    {
        public Task<TaskLoadResult> LoadAsync(TaskId taskId, CancellationToken cancellationToken = default) => inner.LoadAsync(taskId, cancellationToken);

        public Task<TaskSaveResult> SaveAsync(TaskSnapshot snapshot, StateRevisionToken expectedRevision, CancellationToken cancellationToken = default) =>
            Task.FromResult<TaskSaveResult>(new TaskSaveConflict(snapshot.Id));

        public Task<TaskSaveResult> CreateAsync(TaskSnapshot snapshot, CancellationToken cancellationToken = default) => inner.CreateAsync(snapshot, cancellationToken);
    }

    [Fact]
    public async Task A_task_closure_conflict_after_the_effect_repeats_nothing_keeps_the_result_and_is_reported_explicitly()
    {
        var directory = System.IO.Directory.CreateTempSubdirectory("jarvis-close-").FullName;
        try
        {
            var processes = new RecordingProcesses();
            var database = new SqliteDatabase(Path.Combine(directory, "jarvis.db"));
            var store = new SqliteStateStore(database);
            var journal = new ExecutionJournal(database);
            var ledger = new OwnerApprovalLedger();
            var invocations = new SqliteInvocationStore(database, TestApps.Catalog);
            var clock = new SystemClock();
            var ids = new GuidIdentityGenerator();
            var environment = EnvironmentReference.Create("local");
            var events = new EventPublicationCoordinator(ids, new JsonFactPayloadMaterializer(), new JsonlEventLog(Path.Combine(directory, "events.jsonl")));
            var tasks = new TaskLifecycleService(store, clock, ids, new LocalReadinessPort(ledger), new SqliteRequirementQuery(store), new LocalExecutorAssignment(), events, environment);
            var operations = new OperationWorkflowService(store, store, clock, ids, events, environment);
            var execution = new ProtectedCapabilityExecutionService(
                store, store, store, invocations, new JsonlAuditLog(Path.Combine(directory, "audit.jsonl")), new LocalOwnerPolicy(ledger, TestApps.Catalog),
                new LocalCapabilityRuntime(processes, journal, ledger, 999, TestApps.Catalog), clock, ids, events, environment);
            var closure = new TaskClosureService(new ConflictingTasks(store), store, new JournalAttemptResultPort(journal), clock, ids, events, environment);
            var bridge = new ProtectedActionService(tasks, operations, execution, closure, ledger, invocations, ids, TestApps.Catalog);

            var registry = WindowsTools.CreateRegistry(new StatusStub(), bridge, processes, 999, TestApps.Catalog);
            var brain = new BrainService(
                new ScriptLlm(new LlmResponse(null, [new ToolCall("c", "open_application", "{\"name\":\"notepad\"}")], null), new LlmResponse("ok", [], null)),
                registry,
                new AutoGate(true));
            await brain.RespondAsync("open");

            var tool = brain.History.Last(m => m.Role == ChatRole.Tool).Content!;
            Assert.Single(processes.Started);
            Assert.Contains("success", tool);
            Assert.Contains("RepositoryConflict", tool);

            // The Operation result is authoritative and complete; only the Task lifecycle stayed incomplete.
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT json_extract(json, '$.state') FROM tasks";
            Assert.Equal("RUNNING", (string)command.ExecuteScalar()!);
            Assert.Equal("(RUNNING although its operations succeeded: not closed)", TaskReport.Create(database).Split("  ").Last().Trim());
        }
        finally
        {
            try
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task The_report_lists_open_tasks_and_never_changes_anything()
    {
        var directory = System.IO.Directory.CreateTempSubdirectory("jarvis-report-").FullName;
        try
        {
            var database = new SqliteDatabase(Path.Combine(directory, "jarvis.db"));
            var store = new SqliteStateStore(database);
            var running = new TaskSnapshot(TaskId.Create("legacy"), TaskState.Running, null, ExecutorReference.Create("h"), ExecutionAttemptId.Create("e"), null);
            Assert.IsType<TaskSaved>(await store.CreateAsync(running));
            var before = TaskReport.Create(database);
            Assert.Contains("RUNNING: 1", before);
            Assert.Contains("legacy", before);
            Assert.Equal(before, TaskReport.Create(database));
        }
        finally
        {
            try
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}

public class LocalPolicyAndRuntimeTests
{
    private static readonly TaskId Task1 = TaskId.Create("task-1");
    private static readonly OperationId Op1 = OperationId.Create("op-1");
    private static readonly OperationAttemptId Attempt1 = OperationAttemptId.Create("oa-1");

    private sealed class ForeignInvocation : CapabilityInvocationReference
    {
    }

    private static CapabilityPolicyRequest PolicyRequest(CapabilityInvocationReference invocation, TaskId? task = null) =>
        new(task ?? Task1, Op1, Attempt1, invocation, ActorIdentity.ForAgent(AgentId.Create("jarvis")), PrincipalId.Create("owner-local"), EvidenceReference.Create("intent"));

    private static CapabilityExecutionRequest RuntimeRequest(CapabilityInvocationReference invocation, EvidenceReference authorization, OperationAttemptId? attempt = null) =>
        new(Task1, Op1, attempt ?? Attempt1, invocation, ActorIdentity.ForAgent(AgentId.Create("jarvis")), PrincipalId.Create("owner-local"), authorization, EvidenceReference.Create("intent"));

    private static LocalCapabilityInvocation Open(string name = "Notepad") => LocalCapabilityInvocation.From(LocalCapabilityKind.OpenInstalledApplication, TestApps.IdOf(name), TestApps.Catalog)!;

    private static LocalCapabilityInvocation Terminate(string name) => LocalCapabilityInvocation.From(LocalCapabilityKind.TerminateProcess, name)!;

    [Fact]
    public async Task Policy_allows_only_the_exact_approved_invocation_once()
    {
        var ledger = new OwnerApprovalLedger();
        var policy = new LocalOwnerPolicy(ledger, TestApps.Catalog);
        Assert.IsType<CapabilityPolicyDecision.Deny>(await policy.DecideAsync(PolicyRequest(Open())));

        ledger.IssuePolicyGrant(Task1, Open());
        Assert.IsType<CapabilityPolicyDecision.Deny>(await policy.DecideAsync(PolicyRequest(Open("Calculator"))));
        Assert.IsType<CapabilityPolicyDecision.Deny>(await policy.DecideAsync(PolicyRequest(Terminate("notepad"))));
        Assert.IsType<CapabilityPolicyDecision.Deny>(await policy.DecideAsync(PolicyRequest(Open(), TaskId.Create("other-task"))));
        Assert.IsType<CapabilityPolicyDecision.Allow>(await policy.DecideAsync(PolicyRequest(Open())));
        Assert.IsType<CapabilityPolicyDecision.Deny>(await policy.DecideAsync(PolicyRequest(Open())));
    }

    [Fact]
    public async Task Policy_denies_an_unregistered_capability_even_with_an_approval_on_file()
    {
        var ledger = new OwnerApprovalLedger();
        ledger.IssuePolicyGrant(Task1, Open());
        Assert.IsType<CapabilityPolicyDecision.Deny>(await new LocalOwnerPolicy(ledger, TestApps.Catalog).DecideAsync(PolicyRequest(new ForeignInvocation())));
    }

    [Fact]
    public void The_policy_has_no_input_a_model_could_supply_and_no_wildcard()
    {
        Assert.Equal(typeof(CapabilityPolicyRequest), typeof(LocalOwnerPolicy).GetMethod("DecideAsync")!.GetParameters()[0].ParameterType);
        Assert.DoesNotContain(typeof(LocalCapabilityInvocation).GetProperties(), p => p.Name is "Path" or "Command" or "Pid" or "Arguments");
        Assert.Null(LocalCapabilityInvocation.From(LocalCapabilityKind.OpenInstalledApplication, "C:\\Windows\\System32\\cmd.exe", TestApps.Catalog));
        Assert.Null(LocalCapabilityInvocation.From(LocalCapabilityKind.OpenInstalledApplication, "app-000000000000", TestApps.Catalog));
        Assert.Null(LocalCapabilityInvocation.From(LocalCapabilityKind.TerminateProcess, "1234"));
        Assert.Null(LocalCapabilityInvocation.From((LocalCapabilityKind)99, "notepad"));
    }

    [Fact]
    public void The_same_intent_is_the_same_invocation_and_different_intent_is_not()
    {
        Assert.Equal(Open("Notepad"), Open("notepad"));
        Assert.NotEqual(Open("Notepad"), Open("Calculator"));
        Assert.NotEqual<LocalCapabilityInvocation>(Open("Notepad"), Terminate("notepad"));
    }

    private sealed class RuntimeRig : IDisposable
    {
        public readonly string Directory = System.IO.Directory.CreateTempSubdirectory("jarvis-rt-").FullName;
        public readonly RecordingProcesses Processes;
        public readonly ExecutionJournal Journal;
        public readonly OwnerApprovalLedger Ledger = new();
        public readonly LocalCapabilityRuntime Runtime;

        public RuntimeRig(RecordingProcesses processes, int ownPid = 999)
        {
            Processes = processes;
            Journal = new ExecutionJournal(new SqliteDatabase(Path.Combine(Directory, "j.db")));
            Runtime = new LocalCapabilityRuntime(processes, Journal, Ledger, ownPid, TestApps.Catalog);
        }

        public EvidenceReference Authorize(LocalCapabilityInvocation invocation)
        {
            if (invocation.Kind.IsLowRisk())
            {
                Ledger.IssuePolicyGrant(Task1, invocation);
            }
            else
            {
                Ledger.Issue(Task1, invocation);
            }

            return Ledger.TryAuthorize(Task1, invocation)!;
        }

        public void Dispose()
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task The_runtime_executes_open_from_the_trusted_catalog_target_and_records_the_outcome()
    {
        using var rig = new RuntimeRig(new RecordingProcesses());
        var invocation = Open();
        var result = await rig.Runtime.ExecuteAsync(RuntimeRequest(invocation, rig.Authorize(invocation)));
        var outcome = Assert.IsType<CapabilityExecutionResult.Outcome>(result);
        Assert.True(outcome.Result.IsSuccess);
        Assert.Equal([TestApps.TargetOf("Notepad")], rig.Processes.Started);
        Assert.Equal(ExecutionJournal.Completed, rig.Journal.Find(Attempt1)!.State);
    }

    [Fact]
    public async Task The_same_attempt_is_never_blindly_executed_twice()
    {
        using var rig = new RuntimeRig(new RecordingProcesses());
        var invocation = Open();
        var request = RuntimeRequest(invocation, rig.Authorize(invocation));
        var first = Assert.IsType<CapabilityExecutionResult.Outcome>(await rig.Runtime.ExecuteAsync(request));
        var second = Assert.IsType<CapabilityExecutionResult.Outcome>(await rig.Runtime.ExecuteAsync(request));
        Assert.Single(rig.Processes.Started);
        Assert.Equal(first.Result, second.Result);
        Assert.Equal(first.ExecutionEvidence, second.ExecutionEvidence);
    }

    [Fact]
    public async Task An_attempt_that_started_but_never_recorded_a_result_is_unknown_and_not_repeated()
    {
        using var rig = new RuntimeRig(new RecordingProcesses());
        Assert.True(rig.Journal.TryBegin(Attempt1, Task1, Op1, 1));
        var invocation = Open();
        var outcome = Assert.IsType<CapabilityExecutionResult.Outcome>(await rig.Runtime.ExecuteAsync(RuntimeRequest(invocation, rig.Authorize(invocation))));
        Assert.True(outcome.Result.IsUnknownOutcome);
        Assert.Empty(rig.Processes.Started);
    }

    [Fact]
    public async Task The_runtime_rechecks_authorization_capability_and_targets()
    {
        // No matching authorization: refused, nothing started.
        using (var rig = new RuntimeRig(new RecordingProcesses()))
        {
            var outcome = Assert.IsType<CapabilityExecutionResult.Outcome>(
                await rig.Runtime.ExecuteAsync(RuntimeRequest(Open(), EvidenceReference.Create("model-made-this-up"))));
            Assert.Same(FailureClass.PolicyFailure, outcome.Result.Classification);
            Assert.Empty(rig.Processes.Started);
        }

        // An authorization issued for a different invocation does not carry over.
        using (var rig = new RuntimeRig(new RecordingProcesses()))
        {
            var authorization = rig.Authorize(Open("Calculator"));
            var outcome = Assert.IsType<CapabilityExecutionResult.Outcome>(await rig.Runtime.ExecuteAsync(RuntimeRequest(Open("Notepad"), authorization)));
            Assert.Same(FailureClass.PolicyFailure, outcome.Result.Classification);
            Assert.Empty(rig.Processes.Started);
        }

        // A capability the runtime does not know.
        using (var rig = new RuntimeRig(new RecordingProcesses()))
        {
            var outcome = Assert.IsType<CapabilityExecutionResult.Outcome>(
                await rig.Runtime.ExecuteAsync(RuntimeRequest(new ForeignInvocation(), EvidenceReference.Create("x"))));
            Assert.Same(FailureClass.PolicyFailure, outcome.Result.Classification);
        }
    }

    [Theory]
    [InlineData("lsass", 1)]
    [InlineData("svchost", 1)]
    [InlineData("explorer", 1)]
    [InlineData("dotnet", 1)]
    [InlineData("selfapp", 999)]
    public async Task The_runtime_refuses_protected_and_own_processes_even_with_valid_authorization(string name, int pid)
    {
        using var rig = new RuntimeRig(new RecordingProcesses(new ProcessInfo(name, pid, 1, 1)));
        var invocation = Terminate(name);
        var outcome = Assert.IsType<CapabilityExecutionResult.Outcome>(await rig.Runtime.ExecuteAsync(RuntimeRequest(invocation, rig.Authorize(invocation))));
        Assert.Same(FailureClass.PolicyFailure, outcome.Result.Classification);
        Assert.Empty(rig.Processes.Terminated);
    }

    [Fact]
    public async Task The_runtime_refuses_ambiguous_targets_and_reports_a_missing_one_as_a_permanent_failure()
    {
        using var many = new RuntimeRig(new RecordingProcesses(new ProcessInfo("twice", 1, 1, 1), new ProcessInfo("twice", 2, 1, 1)));
        var invocation = Terminate("twice");
        var refused = Assert.IsType<CapabilityExecutionResult.Outcome>(await many.Runtime.ExecuteAsync(RuntimeRequest(invocation, many.Authorize(invocation))));
        Assert.Same(FailureClass.PolicyFailure, refused.Result.Classification);
        Assert.Empty(many.Processes.Terminated);

        using var none = new RuntimeRig(new RecordingProcesses());
        var ghost = Terminate("ghost");
        var missing = Assert.IsType<CapabilityExecutionResult.Outcome>(await none.Runtime.ExecuteAsync(RuntimeRequest(ghost, none.Authorize(ghost))));
        Assert.Same(FailureClass.PermanentFailure, missing.Result.Classification);
    }

    [Fact]
    public async Task An_unconfirmed_termination_is_an_unknown_outcome_not_a_failure()
    {
        using var rig = new RuntimeRig(new RecordingProcesses(new ProcessInfo("notepad", 7, 1, 1)) { OnTerminate = _ => false });
        var invocation = Terminate("notepad");
        var outcome = Assert.IsType<CapabilityExecutionResult.Outcome>(await rig.Runtime.ExecuteAsync(RuntimeRequest(invocation, rig.Authorize(invocation))));
        Assert.True(outcome.Result.IsUnknownOutcome);
    }

    [Fact]
    public async Task The_result_port_recovers_completed_attempts_and_reads_a_started_one_as_unknown()
    {
        using var rig = new RuntimeRig(new RecordingProcesses());
        var port = new JournalAttemptResultPort(rig.Journal);
        Assert.IsType<OperationAttemptResult.NotReady>(await port.GetResultAsync(Task1, Op1, Attempt1));

        rig.Journal.TryBegin(Attempt1, Task1, Op1, 1);
        var started = Assert.IsType<OperationAttemptResult.Available>(await port.GetResultAsync(Task1, Op1, Attempt1));
        Assert.True(started.Result.IsUnknownOutcome);

        rig.Journal.Complete(Attempt1, ExecutionResult.Success(), EvidenceReference.Create("e"));
        var done = Assert.IsType<OperationAttemptResult.Available>(await port.GetResultAsync(Task1, Op1, Attempt1));
        Assert.True(done.Result.IsSuccess);
        Assert.Equal("e", done.Evidence.Value);
    }
}

public class SqliteStateStoreTests
{
    private static readonly TaskId Task1 = TaskId.Create("task-1");
    private static readonly OperationId Op1 = OperationId.Create("op-1");

    private sealed class Db : IDisposable
    {
        public readonly string Directory = System.IO.Directory.CreateTempSubdirectory("jarvis-db-").FullName;
        public SqliteDatabase Database => new(Path.Combine(Directory, "s.db"));

        public void Dispose()
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static TaskSnapshot Created() => TaskSnapshot.NewTask(Task1);

    [Fact]
    public async Task Tasks_and_operations_survive_reopening_the_store()
    {
        using var db = new Db();
        var store = new SqliteStateStore(db.Database);
        var saved = Assert.IsType<TaskSaved>(await store.CreateAsync(Created()));
        Assert.IsType<OperationSaved>(await store.CreateAsync(Operation.Create(Task1, Op1), saved.NewRevision));

        var reopened = new SqliteStateStore(db.Database);
        var task = Assert.IsType<TaskLoaded>(await reopened.LoadAsync(Task1));
        Assert.Same(TaskState.Created, task.Snapshot.State);
        var operation = Assert.IsType<OperationLoaded>(await reopened.LoadAsync(Op1));
        Assert.Equal(Task1, operation.Operation.TaskId);
        Assert.IsType<TaskNotFound>(await reopened.LoadAsync(TaskId.Create("none")));
        Assert.IsType<OperationNotFound>(await reopened.LoadAsync(OperationId.Create("none")));
    }

    [Fact]
    public async Task Round_tripping_preserves_every_core_value()
    {
        var task = new TaskSnapshot(Task1, TaskState.Waiting, WaitReason.OutcomeReconciliation, null, null,
            [new EndedExecutionAttempt(ExecutionAttemptId.Create("e1"), AttemptTerminationReason.Waiting)]);
        Assert.Equal(task, SnapshotJson.TaskFromJson(SnapshotJson.ToJson(task)));

        var running = new TaskSnapshot(Task1, TaskState.Running, null, ExecutorReference.Create("host"), ExecutionAttemptId.Create("e2"), null);
        Assert.Equal(running, SnapshotJson.TaskFromJson(SnapshotJson.ToJson(running)));

        var operation = new Operation(Task1, Op1,
            [new CompletedOperationAttempt(OperationAttemptId.Create("a1"), ExecutionAttemptId.Create("e1"), new Timestamp(1), new Timestamp(2),
                ExecutionResult.Classified(FailureClass.UnknownOutcome, [ProducedReference.Create("p")], ExternalEffectStatus.Create("unconfirmed")))],
            new ActiveOperationAttempt(OperationAttemptId.Create("a2"), ExecutionAttemptId.Create("e1"), new Timestamp(3)),
            [new OperationReconciliation(OperationAttemptId.Create("a1"),
                new Jarvis.Core.Reconciliation.ReconciliationDispositionEvidence(Jarvis.Core.Reconciliation.ReconciliationDisposition.SafeFurtherExecution, EvidenceReference.Create("ev")),
                new Timestamp(4))]);
        Assert.Equal(operation, SnapshotJson.OperationFromJson(SnapshotJson.ToJson(operation)));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_stale_revision_is_detected_and_nothing_is_overwritten()
    {
        using var db = new Db();
        var store = new SqliteStateStore(db.Database);
        var created = Assert.IsType<TaskSaved>(await store.CreateAsync(Created()));
        var first = Assert.IsType<TaskSaved>(await store.SaveAsync(Created(), created.NewRevision));
        Assert.IsType<TaskSaveConflict>(await store.SaveAsync(Created(), created.NewRevision));
        Assert.IsType<TaskSaved>(await store.SaveAsync(Created(), first.NewRevision));
        Assert.IsType<TaskSaveConflict>(await store.CreateAsync(Created()));
    }

    [Fact]
    public async Task Operation_writes_are_guarded_by_both_the_operation_and_the_task_revision()
    {
        using var db = new Db();
        var store = new SqliteStateStore(db.Database);
        var task = Assert.IsType<TaskSaved>(await store.CreateAsync(Created()));
        var op = Assert.IsType<OperationSaved>(await store.CreateAsync(Operation.Create(Task1, Op1), task.NewRevision));
        Assert.IsType<OperationConflict>(await store.CreateAsync(Operation.Create(Task1, Op1), task.NewRevision));

        var newTask = Assert.IsType<TaskSaved>(await store.SaveAsync(Created(), task.NewRevision));
        Assert.IsType<TaskRevisionConflict>(await store.SaveAsync(Operation.Create(Task1, Op1), op.NewRevision, task.NewRevision));
        Assert.IsType<TaskRevisionConflict>(await store.CreateAsync(Operation.Create(Task1, OperationId.Create("op-2")), task.NewRevision));
        var saved = Assert.IsType<OperationSaved>(await store.SaveAsync(Operation.Create(Task1, Op1), op.NewRevision, newTask.NewRevision));
        Assert.IsType<OperationConflict>(await store.SaveAsync(Operation.Create(Task1, Op1), op.NewRevision, newTask.NewRevision));
        Assert.NotSame(op.NewRevision, saved.NewRevision);
    }

    [Fact]
    public async Task The_operation_and_task_commit_is_atomic()
    {
        using var db = new Db();
        var store = new SqliteStateStore(db.Database);
        var task = Assert.IsType<TaskSaved>(await store.CreateAsync(Created()));
        var op = Assert.IsType<OperationSaved>(await store.CreateAsync(Operation.Create(Task1, Op1), task.NewRevision));
        var changedOperation = new Operation(Task1, Op1, null, new ActiveOperationAttempt(OperationAttemptId.Create("a"), ExecutionAttemptId.Create("e"), new Timestamp(1)), null);
        var changedTask = new TaskSnapshot(Task1, TaskState.Ready, null, null, null, null);

        // The operation moves on, so its first revision is stale. The task update inside the commit must be rolled back.
        var opNow = Assert.IsType<OperationSaved>(await store.SaveAsync(Operation.Create(Task1, Op1), op.NewRevision, task.NewRevision));
        Assert.IsType<OperationTaskCommitResult.OperationConflict>(await store.CommitAsync(changedOperation, changedTask, op.NewRevision, task.NewRevision));
        Assert.Same(TaskState.Created, Assert.IsType<TaskLoaded>(await store.LoadAsync(Task1)).Snapshot.State);
        Assert.Null(Assert.IsType<OperationLoaded>(await store.LoadAsync(Op1)).Operation.ActiveAttempt);

        // The task moves on, so its first revision is stale. The operation is not touched either.
        var taskNow = Assert.IsType<TaskSaved>(await store.SaveAsync(Created(), task.NewRevision));
        Assert.IsType<OperationTaskCommitResult.TaskConflict>(await store.CommitAsync(changedOperation, changedTask, opNow.NewRevision, task.NewRevision));
        Assert.Null(Assert.IsType<OperationLoaded>(await store.LoadAsync(Op1)).Operation.ActiveAttempt);
        Assert.Same(TaskState.Created, Assert.IsType<TaskLoaded>(await store.LoadAsync(Task1)).Snapshot.State);

        // Both current: both change together.
        Assert.IsType<OperationTaskCommitResult.Committed>(await store.CommitAsync(changedOperation, changedTask, opNow.NewRevision, taskNow.NewRevision));
        Assert.NotNull(Assert.IsType<OperationLoaded>(await store.LoadAsync(Op1)).Operation.ActiveAttempt);
        Assert.Same(TaskState.Ready, Assert.IsType<TaskLoaded>(await store.LoadAsync(Task1)).Snapshot.State);

        // And once committed, the same tokens are stale again.
        Assert.IsType<OperationTaskCommitResult.TaskConflict>(await store.CommitAsync(changedOperation, changedTask, opNow.NewRevision, taskNow.NewRevision));
    }

    [Fact]
    public async Task Tokens_from_another_store_are_refused()
    {
        using var db = new Db();
        var store = new SqliteStateStore(db.Database);
        await store.CreateAsync(Created());
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SaveAsync(Created(), new ForeignToken()));
    }

    private sealed class ForeignToken : StateRevisionToken
    {
    }

    [Fact]
    public async Task The_invocation_binding_is_insert_only_and_survives_reopening()
    {
        using var db = new Db();
        var invocations = new SqliteInvocationStore(db.Database, TestApps.Catalog);
        Assert.IsType<CapabilityIntentResult.NotConfigured>(await invocations.ResolveAsync(Task1, Op1));
        Assert.True(invocations.Bind(Op1, LocalCapabilityInvocation.From(LocalCapabilityKind.OpenInstalledApplication, TestApps.IdOf("Notepad"), TestApps.Catalog)!));
        Assert.False(invocations.Bind(Op1, LocalCapabilityInvocation.From(LocalCapabilityKind.TerminateProcess, "notepad")!));

        var reopened = new SqliteInvocationStore(db.Database, TestApps.Catalog);
        var resolved = Assert.IsType<CapabilityIntentResult.Resolved>(await reopened.ResolveAsync(Task1, Op1));
        Assert.Equal(LocalCapabilityInvocation.From(LocalCapabilityKind.OpenInstalledApplication, TestApps.IdOf("Notepad"), TestApps.Catalog), resolved.Invocation);
    }

    [Fact]
    public async Task The_requirement_query_sees_an_unresolved_unknown_outcome()
    {
        using var db = new Db();
        var store = new SqliteStateStore(db.Database);
        var task = Assert.IsType<TaskSaved>(await store.CreateAsync(Created()));
        var unknown = new Operation(Task1, Op1,
            [new CompletedOperationAttempt(OperationAttemptId.Create("a1"), ExecutionAttemptId.Create("e1"), new Timestamp(1), new Timestamp(2), ExecutionResult.Classified(FailureClass.UnknownOutcome))],
            null, null);
        await store.CreateAsync(unknown, task.NewRevision);
        var query = new SqliteRequirementQuery(store);
        Assert.IsType<OperationRequirementResult.OutcomeReconciliationPending>(await query.QueryAsync(Task1));
        Assert.IsType<OperationRequirementResult.Clear>(await query.QueryAsync(TaskId.Create("other")));
    }
}

public class RealProcessEndToEndTests
{
    [Fact]
    public async Task A_disposable_real_process_is_terminated_through_the_full_protected_path_and_nothing_else_is_touched()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var unique = "jarvistest" + Guid.NewGuid().ToString("N")[..10];
        var tools = System.IO.Directory.CreateTempSubdirectory("jarvis-proc-").FullName;
        var copy = Path.Combine(tools, unique + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), copy);
        using var child = Process.Start(new ProcessStartInfo(copy, "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        var data = System.IO.Directory.CreateTempSubdirectory("jarvis-e2e-").FullName;
        try
        {
            var runtime = LocalRuntime.Create(data);
            var registry = WindowsTools.CreateRegistry(new StatusStub(), runtime.Executor, null, null, runtime.Catalog);
            var brain = new BrainService(
                new ScriptLlm(new LlmResponse(null, [new ToolCall("c", "terminate_process", JsonSerializer.Serialize(new { name = unique }))], null), new LlmResponse("closed", [], null)),
                registry,
                new AutoGate(true));
            await brain.RespondAsync("close it");

            Assert.True(child.WaitForExit(8000), "the disposable process should have been terminated");
            var audit = File.ReadAllLines(runtime.AuditPath).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("record").GetString()!).ToArray();
            Assert.Equal(["intent", "completion"], audit);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }

            foreach (var directory in new[] { tools, data })
            {
                try
                {
                    System.IO.Directory.Delete(directory, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
