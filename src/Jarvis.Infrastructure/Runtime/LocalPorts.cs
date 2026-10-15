using Jarvis.Application.Ports;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Desktop;
using Microsoft.Data.Sqlite;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// What authorizes a protected capability, per Task: the exact invocation, usable for ONE protected try. Two kinds exist and they are
/// never mixed up. An OWNER APPROVAL is created only by the product bridge after the approval gate said yes to that exact call, and is
/// the only way to authorize a capability that needs the owner (closing an application). A POLICY GRANT is the standing local rule
/// for the low-risk class (opening an ordinary catalog application): it carries a different evidence label and can never be used for
/// a capability that needs the owner. Either is consumed when Policy allows it and is checked again by the Capability Runtime. A model
/// can neither create nor reuse one.
/// </summary>
public sealed class OwnerApprovalLedger
{
    private sealed class Ticket(string id, LocalCapabilityInvocation invocation, bool standing)
    {
        public string Id { get; } = id;

        public bool Standing { get; } = standing;

        public LocalCapabilityInvocation Invocation { get; } = invocation;

        public bool Authorized { get; set; }
    }

    private readonly Dictionary<string, Ticket> _byTask = [];
    private readonly object _gate = new();

    /// <summary>Records the owner's approval of one invocation for one Task. A Task has at most one approval.</summary>
    public string Issue(TaskId taskId, LocalCapabilityInvocation invocation)
    {
        lock (_gate)
        {
            if (invocation.Kind.IsAlwaysLowRisk())
            {
                throw new InvalidOperationException("A low-risk capability is authorized by policy, not by an owner approval.");
            }

            var ticket = new Ticket(Guid.CreateVersion7().ToString("N"), invocation, standing: false);
            return _byTask.TryAdd(taskId.Value, ticket) ? ticket.Id : throw new InvalidOperationException("This Task already has an owner approval.");
        }
    }

    /// <summary>Records the standing policy grant for one low-risk invocation of one Task. Refused for any capability that needs the owner.</summary>
    public string IssuePolicyGrant(TaskId taskId, LocalCapabilityInvocation invocation)
    {
        lock (_gate)
        {
            if (invocation.Kind.AlwaysNeedsOwner())
            {
                throw new InvalidOperationException("Only a low-risk capability can be authorized by a policy grant.");
            }

            var ticket = new Ticket(Guid.CreateVersion7().ToString("N"), invocation, standing: true);
            return _byTask.TryAdd(taskId.Value, ticket) ? ticket.Id : throw new InvalidOperationException("This Task already has an authorization.");
        }
    }

    public EvidenceReference? PendingApprovalFor(TaskId taskId)
    {
        lock (_gate)
        {
            return _byTask.TryGetValue(taskId.Value, out var ticket) && !ticket.Authorized
                ? EvidenceReference.Create($"{(ticket.Standing ? "policy-grant" : "owner-approval")}:{ticket.Id}")
                : null;
        }
    }

    /// <summary>
    /// Which kind of authorization the invocation must carry. Fixed kinds decide it themselves; a context-classified kind (a UI control) must
    /// be told by the caller, from the live classification, and is refused if it is not.
    /// </summary>
    private static bool? ExpectedStanding(LocalCapabilityInvocation invocation, bool? lowRisk) =>
        invocation.Kind.IsAlwaysLowRisk() ? true
        : invocation.Kind.AlwaysNeedsOwner() ? false
        : lowRisk;

    /// <summary>Allows the approved invocation exactly once. Anything else (no approval, another invocation, already used) is refused.</summary>
    public EvidenceReference? TryAuthorize(TaskId taskId, LocalCapabilityInvocation invocation, bool? lowRisk = null)
    {
        lock (_gate)
        {
            if (ExpectedStanding(invocation, lowRisk) is not { } expectStanding
                || !_byTask.TryGetValue(taskId.Value, out var ticket) || ticket.Authorized || !ticket.Invocation.Equals(invocation)
                || ticket.Standing != expectStanding)
            {
                return null;
            }

            ticket.Authorized = true;
            return EvidenceReference.Create($"{(ticket.Standing ? "policy-authorization" : "owner-authorization")}:{ticket.Id}");
        }
    }

    /// <summary>The Capability Runtime's independent check that this authorization was issued for exactly this Task and invocation.</summary>
    public bool Verify(EvidenceReference authorization, TaskId taskId, LocalCapabilityInvocation invocation, bool? lowRisk = null)
    {
        lock (_gate)
        {
            return ExpectedStanding(invocation, lowRisk) is { } expectStanding
                   && _byTask.TryGetValue(taskId.Value, out var ticket)
                   && ticket.Authorized
                   && ticket.Invocation.Equals(invocation)
                   && ticket.Standing == expectStanding
                   && authorization.Value == $"{(ticket.Standing ? "policy-authorization" : "owner-authorization")}:{ticket.Id}";
        }
    }
}

/// <summary>
/// The local product policy (PDP). A protected capability is allowed only if it is one of the two known capabilities and it is the exact
/// invocation authorized for this Task, once: opening an ordinary catalog application by the standing low-risk policy grant (and only
/// if the catalog still says the application is launchable and not restricted), closing an application only by the owner's approval.
/// Everything else is denied. No wildcard authority, no model input.
/// </summary>
public sealed class LocalOwnerPolicy(
    OwnerApprovalLedger ledger, IApplicationCatalog catalog, DesktopControl? desktop = null, Computer.ComputerControl? computer = null,
    Control.ControlSuite? control = null) : ICapabilityPolicyDecisionPort
{
    private readonly ActionClassifier _classifier = new(catalog, desktop ?? DesktopControl.Default, computer, control);

    public Task<CapabilityPolicyDecision> DecideAsync(CapabilityPolicyRequest request, CancellationToken cancellationToken = default)
    {
        // The class is decided again here from the live catalog and desktop: the window, the control and the application must still be
        // what was asked for, and the authorization on file must be of the kind that class requires.
        CapabilityPolicyDecision decision = new CapabilityPolicyDecision.Deny();
        if (request.Invocation is LocalCapabilityInvocation invocation && Enum.IsDefined(invocation.Kind))
        {
            var verdict = _classifier.Classify(invocation);
            if (verdict.Class != ActionClass.Deny
                && ledger.TryAuthorize(request.TaskId, invocation, verdict.Class == ActionClass.LowRisk) is { } authorization)
            {
                decision = new CapabilityPolicyDecision.Allow(authorization);
            }
        }

        return Task.FromResult(decision);
    }
}

/// <summary>A Task created for an authorized action is ready exactly when its authorization (owner approval or policy grant) exists. That is the cause.</summary>
public sealed class LocalReadinessPort(OwnerApprovalLedger ledger) : ITaskReadinessDecisionPort
{
    public Task<ReadinessDecision> DecideReadinessAsync(TaskSnapshot task, CancellationToken cancellationToken = default) =>
        Task.FromResult<ReadinessDecision>(ledger.PendingApprovalFor(task.Id) is { } cause
            ? new ReadinessDecision.Ready(cause)
            : new ReadinessDecision.NotReady());
}

/// <summary>The single local host runs every Task.</summary>
public sealed class LocalExecutorAssignment : ITaskExecutorAssignmentPort
{
    public static readonly ExecutorReference Host = ExecutorReference.Create("jarvis-local-host");

    public Task<ExecutorAssignmentResult> AssignPrimaryExecutorAsync(TaskId taskId, CancellationToken cancellationToken = default) =>
        Task.FromResult<ExecutorAssignmentResult>(new ExecutorAssignmentResult.Assigned(Host));
}

/// <summary>Reads the stored Operations of a Task: pending if any has an unresolved Unknown Outcome.</summary>
public sealed class SqliteRequirementQuery(SqliteStateStore store) : IOperationRequirementQueryPort
{
    public Task<OperationRequirementResult> QueryAsync(TaskId taskId, CancellationToken cancellationToken = default)
    {
        try
        {
            return Task.FromResult<OperationRequirementResult>(store.OperationsOf(taskId).Any(o => o.HasUnresolvedUnknownOutcome)
                ? new OperationRequirementResult.OutcomeReconciliationPending()
                : new OperationRequirementResult.Clear());
        }
        catch (Exception failure) when (failure is SqliteException or InvalidDataException)
        {
            return Task.FromResult<OperationRequirementResult>(new OperationRequirementResult.Unavailable());
        }
    }
}

/// <summary>
/// Binds each Operation to its immutable capability invocation (insert-only, durable) and resolves it later. The same OperationId
/// always resolves to the same invocation; a different intent needs a new Operation.
/// </summary>
public sealed class SqliteInvocationStore(SqliteDatabase database, IApplicationCatalog catalog) : IOperationCapabilityIntentPort
{
    public bool Bind(OperationId operationId, LocalCapabilityInvocation invocation)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO invocations (operation_id, kind, name) VALUES ($op, $kind, $name)";
        command.Parameters.AddWithValue("$op", operationId.Value);
        command.Parameters.AddWithValue("$kind", invocation.Kind.ToString());
        command.Parameters.AddWithValue("$name", invocation.Name);
        return command.ExecuteNonQuery() == 1;
    }

    public Task<CapabilityIntentResult> ResolveAsync(TaskId taskId, OperationId operationId, CancellationToken cancellationToken = default)
    {
        try
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT kind, name FROM invocations WHERE operation_id = $op";
            command.Parameters.AddWithValue("$op", operationId.Value);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return Task.FromResult<CapabilityIntentResult>(new CapabilityIntentResult.NotConfigured());
            }

            var invocation = Enum.TryParse<LocalCapabilityKind>(reader.GetString(0), out var kind)
                ? LocalCapabilityInvocation.From(kind, reader.GetString(1), catalog)
                : null;
            return Task.FromResult<CapabilityIntentResult>(invocation is null
                ? new CapabilityIntentResult.Unavailable()
                : new CapabilityIntentResult.Resolved(invocation));
        }
        catch (SqliteException)
        {
            return Task.FromResult<CapabilityIntentResult>(new CapabilityIntentResult.Unavailable());
        }
    }
}

public sealed record JournalEntry(string State, ExecutionResult? Result, EvidenceReference? Evidence);

/// <summary>
/// The durable execution journal behind the Capability Runtime: a row per Operation Attempt, written BEFORE the effect ("started")
/// and completed after it. OperationAttemptId is its key, so presenting the same attempt again can find the earlier record and never
/// has to repeat the effect. Not exactly-once: a crash between effect and completion leaves "started", which reads as Unknown Outcome.
/// </summary>
public sealed class ExecutionJournal(SqliteDatabase database)
{
    public const string Started = "started";
    public const string Completed = "completed";

    public bool TryBegin(OperationAttemptId attemptId, TaskId taskId, OperationId operationId, long nowMs)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO executions (attempt_id, task_id, operation_id, state, started_at) VALUES ($a, $t, $o, 'started', $at)";
        command.Parameters.AddWithValue("$a", attemptId.Value);
        command.Parameters.AddWithValue("$t", taskId.Value);
        command.Parameters.AddWithValue("$o", operationId.Value);
        command.Parameters.AddWithValue("$at", nowMs);
        return command.ExecuteNonQuery() == 1;
    }

    public JournalEntry? Find(OperationAttemptId attemptId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state, result_json, evidence FROM executions WHERE attempt_id = $a";
        command.Parameters.AddWithValue("$a", attemptId.Value);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new JournalEntry(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : SnapshotJson.ResultFromJson(reader.GetString(1)),
            reader.IsDBNull(2) ? null : EvidenceReference.Create(reader.GetString(2)));
    }

    /// <summary>What the durable record says about a Task: nothing begun, a known result, or begun without a known result.</summary>
    public Jarvis.Brain.ExecutionFact FactOf(string taskId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state, result_json FROM executions WHERE task_id = $t ORDER BY started_at";
        command.Parameters.AddWithValue("$t", taskId);
        using var reader = command.ExecuteReader();
        var any = false;
        var fact = Jarvis.Brain.ExecutionFact.Succeeded;
        while (reader.Read())
        {
            any = true;
            if (reader.GetString(0) != Completed || reader.IsDBNull(1))
            {
                // Started without a recorded result: the capability may have been invoked, so the outcome is unknown.
                return Jarvis.Brain.ExecutionFact.UnknownOutcome;
            }

            var result = SnapshotJson.ResultFromJson(reader.GetString(1));
            if (result.IsUnknownOutcome)
            {
                return Jarvis.Brain.ExecutionFact.UnknownOutcome;
            }

            if (!result.IsSuccess)
            {
                fact = Jarvis.Brain.ExecutionFact.KnownFailure;
            }
        }

        return any ? fact : Jarvis.Brain.ExecutionFact.NotInvoked;
    }

    public void Complete(OperationAttemptId attemptId, ExecutionResult result, EvidenceReference evidence)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE executions SET state = 'completed', result_json = $r, evidence = $e WHERE attempt_id = $a AND state = 'started'";
        command.Parameters.AddWithValue("$r", SnapshotJson.ToJson(result));
        command.Parameters.AddWithValue("$e", evidence.Value);
        command.Parameters.AddWithValue("$a", attemptId.Value);
        if (command.ExecuteNonQuery() != 1)
        {
            throw new InvalidOperationException("The execution journal entry could not be completed.");
        }
    }
}

/// <summary>
/// Recovers the authoritative result of an attempt from the execution journal, so a completion that could not be persisted can be
/// finished later without repeating the effect. A started-but-never-completed attempt is an Unknown Outcome, never "nothing happened".
/// </summary>
public sealed class JournalAttemptResultPort(ExecutionJournal journal) : IOperationAttemptResultPort
{
    public Task<OperationAttemptResult> GetResultAsync(
        TaskId taskId, OperationId operationId, OperationAttemptId attemptId, CancellationToken cancellationToken = default)
    {
        var entry = journal.Find(attemptId);
        OperationAttemptResult result = entry switch
        {
            null => new OperationAttemptResult.NotReady(),
            { State: ExecutionJournal.Completed, Result: { } known, Evidence: { } evidence } => new OperationAttemptResult.Available(known, evidence),
            _ => new OperationAttemptResult.Available(
                ExecutionResult.Classified(FailureClass.UnknownOutcome),
                EvidenceReference.Create($"execution-journal:started-without-result:{attemptId.Value}")),
        };
        return Task.FromResult(result);
    }
}
