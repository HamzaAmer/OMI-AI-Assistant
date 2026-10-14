using Jarvis.Application.Events;
using Jarvis.Application.OperationWorkflows;
using Jarvis.Application.Ports;
using Jarvis.Application.TaskWorkflows;
using Jarvis.Core.Identity;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.Platform;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// The composition of the local v0.1 runtime: real adapters wired to the Application ports and workflows. State lives under one data
/// directory (SQLite database, audit trail, event log), outside the repository. Only the Host calls this.
/// </summary>
public sealed class LocalRuntime
{
    private LocalRuntime()
    {
    }

    public required IReversibleActionExecutor Executor { get; init; }

    public required SqliteStateStore Store { get; init; }

    public required ExecutionJournal Journal { get; init; }

    public required OwnerApprovalLedger Ledger { get; init; }

    public required IOperationAttemptResultPort ResultPort { get; init; }

    public required IApplicationCatalog Catalog { get; init; }

    public required DesktopControl Desktop { get; init; }

    public required Computer.ComputerControl Computer { get; init; }

    public required Control.ControlSuite Control { get; init; }

    public required string DatabasePath { get; init; }

    public required string AuditPath { get; init; }

    public required string EventsPath { get; init; }

    public static string DefaultDataDirectory(Func<string, string?> getEnvironmentVariable) =>
        getEnvironmentVariable("JARVIS_DATA_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JARVIS");

    public static LocalRuntime Create(string dataDirectory, IProcessOperations? processes = null, int? ownProcessId = null, IApplicationCatalog? applications = null, DesktopControl? desktop = null,
        SystemControl.ISystemBackend? system = null, Computer.ComputerControl? computer = null, Control.ControlSuite? control = null)
    {
        var catalog = applications ?? ApplicationCatalog.Default;
        var desk = desktop ?? DesktopControl.Default;
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        // The computer module defaults to the machine's real folders with this runtime's data directory kept private.
        computer ??= Jarvis.Infrastructure.Computer.ComputerControl.ForDataDirectory(dataDirectory);
        Directory.CreateDirectory(dataDirectory);
        control ??= Jarvis.Infrastructure.Control.ControlBackends.CreateDefault(computer, desk, dataDirectory);
        var databasePath = Path.Combine(dataDirectory, "jarvis.db");
        var auditPath = Path.Combine(dataDirectory, "audit.jsonl");
        var eventsPath = Path.Combine(dataDirectory, "events.jsonl");

        var database = new SqliteDatabase(databasePath);
        var store = new SqliteStateStore(database);
        var journal = new ExecutionJournal(database);
        var ledger = new OwnerApprovalLedger();
        var invocations = new SqliteInvocationStore(database, catalog);
        var clock = new SystemClock();
        var ids = new GuidIdentityGenerator();
        var environment = EnvironmentReference.Create("local");
        var events = new EventPublicationCoordinator(ids, new JsonFactPayloadMaterializer(), new JsonlEventLog(eventsPath));

        var tasks = new TaskLifecycleService(
            store, clock, ids, new LocalReadinessPort(ledger), new SqliteRequirementQuery(store), new LocalExecutorAssignment(), events, environment);
        var operations = new OperationWorkflowService(store, store, clock, ids, events, environment);
        var runtime = new LocalCapabilityRuntime(processes ?? new SystemProcessOperations(), journal, ledger, ownProcessId ?? Environment.ProcessId, catalog, desk, system, computer, control);
        var execution = new ProtectedCapabilityExecutionService(
            store, store, store, invocations, new JsonlAuditLog(auditPath), new LocalOwnerPolicy(ledger, catalog, desk, computer, control), runtime, clock, ids, events, environment);

        return new LocalRuntime
        {
            Executor = new ProtectedActionService(
                tasks, operations, execution, new TaskClosureService(store, store, new JournalAttemptResultPort(journal), clock, ids, events, environment), ledger, invocations, ids, catalog, desk, system, computer, control),
            Store = store,
            Journal = journal,
            Ledger = ledger,
            Catalog = catalog,
            Desktop = desk,
            Computer = computer,
            Control = control,
            ResultPort = new JournalAttemptResultPort(journal),
            DatabasePath = databasePath,
            AuditPath = auditPath,
            EventsPath = eventsPath,
        };
    }
}
