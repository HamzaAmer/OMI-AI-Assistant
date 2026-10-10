using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.Ports;

/// <summary>Durable evidence, recorded before a protected Task control step, that a specific authorized command is about to be attempted.</summary>
public sealed record AuditIntent(
    TaskId TaskId,
    ControlCommand Command,
    ActorIdentity Actor,
    PrincipalId InitiatingPrincipal,
    Timestamp At);

/// <summary>The known result of a Task control attempt, as recorded in completion evidence.</summary>
public enum TaskControlAuditOutcome
{
    Applied,
    PolicyDenied,
    PolicyUnavailable,
    SafeBoundaryNotReached,
    SafeBoundaryUnavailable,
    CommandNotApplicable,
    CoreRejected,
    RepositoryConflict,
}

/// <summary>Durable evidence, recorded after the outcome is known, that closes a previously recorded <see cref="AuditIntent"/>.</summary>
public sealed record AuditCompletionEvidence(
    EvidenceReference Intent,
    TaskId TaskId,
    ControlCommand Command,
    TaskControlAuditOutcome Outcome,
    Timestamp At);

/// <summary>
/// A security/operational record that a Task change was committed but its Audit Completion Evidence could not be recorded.
/// The committed change is not undone; the gap is surfaced for Audit Reconciliation.
/// </summary>
public sealed record AuditGapIncident(
    EvidenceReference Intent,
    TaskId TaskId,
    ControlCommand Command,
    Timestamp At);

/// <summary>The result of asking for an Audit Intent to be durably recorded.</summary>
public abstract record AuditIntentResult
{
    private protected AuditIntentResult()
    {
    }

    /// <summary>The intent is durable. <see cref="Reference"/> identifies it.</summary>
    public sealed record Recorded(EvidenceReference Reference) : AuditIntentResult;

    /// <summary>The intent could not be durably recorded.</summary>
    public sealed record Unavailable : AuditIntentResult;
}

/// <summary>The result of asking for completion evidence or a gap incident to be durably recorded.</summary>
public abstract record AuditRecordResult
{
    private protected AuditRecordResult()
    {
    }

    public sealed record Recorded : AuditRecordResult;

    public sealed record Unavailable : AuditRecordResult;
}

/// <summary>
/// Audit Port: the application layer's route to the Audit Service. Each method returns only once the evidence is durable, or
/// says it could not be. The port stores nothing itself and chooses no store, buffer or format. Core has no knowledge of it.
/// </summary>
public interface IAuditPort
{
    Task<AuditIntentResult> RecordIntentAsync(AuditIntent intent, CancellationToken cancellationToken = default);

    Task<AuditRecordResult> RecordCompletionAsync(AuditCompletionEvidence completion, CancellationToken cancellationToken = default);

    Task<AuditRecordResult> RecordGapIncidentAsync(AuditGapIncident incident, CancellationToken cancellationToken = default);
}