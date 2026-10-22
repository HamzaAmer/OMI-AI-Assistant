using Omi.Application.Events;
using Omi.Application.OperationWorkflows;
using Omi.Application.Ports;
using Omi.Application.TaskWorkflows;
using Omi.Core.Identity;
using Omi.Infrastructure.Apps;
using Omi.Infrastructure.Desktop;
using Omi.Infrastructure.Platform;
using Omi.Infrastructure.Windows;

namespace Omi.Infrastructure.Runtime;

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
        getEnvironmentVariable("OMI_DATA_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OMI");

    public static LocalRuntime Create(string dataDirectory, IProcessOperations? processes = null, int? ownProcessId = null, IApplicationCatalog? applications = null, DesktopControl? desktop = null,
        SystemControl.ISystemBackend? system = null, Computer.ComputerControl? computer = null, Control.ControlSuite? control = null)
    {
        var catalog = applications ?? ApplicationCatalog.Default;
        var desk = desktop ?? DesktopControl.Default;
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        // The computer module defaults to the machine's real folders with this runtime's data directory kept private.
        computer ??= Omi.Infrastructure.Computer.ComputerControl.ForDataDirectory(dataDirectory);
        Directory.CreateDirectory(dataDirectory);
        control ??= Omi.Infrastructure.Control.ControlBackends.CreateDefault(computer, desk, dataDirectory);
        LegacyMigration.RenameDatabase(dataDirectory);
        var databasePath = Path.Combine(dataDirectory, "omi.db");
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
