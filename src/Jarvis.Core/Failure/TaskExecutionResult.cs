using System.Collections.Immutable;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Failure;

/// <summary>
/// The known aggregate outcome of one Task Execution Attempt, as a Core-owned immutable semantic contract.
/// It uses the frozen Execution Result vocabulary (success or a failure classification, which may be Unknown Outcome,
/// plus produced references and an external-effect status where applicable) at the level of the whole attempt.
/// Core defines no aggregation: the application/orchestration layer builds this value from the execution evidence it
/// knows and passes it to Core, which only checks structure and invariants. It does not embed Operation Attempt
/// details or retry history, and holds typed references only, never free text or reasoning.
/// It is distinct from <see cref="ExecutionResult"/> (the result of one Operation Attempt) and from the Attempt
/// Termination reason (why the attempt stopped), and it is never stored in or applied to the Task: it changes no Task state.
/// </summary>
public sealed record TaskExecutionResult
{
    private readonly ImmutableArray<ProducedReference> _produced;

    private TaskExecutionResult(
        TaskId taskId,
        ExecutionAttemptId executionAttemptId,
        FailureClass? classification,
        IEnumerable<ProducedReference>? produced,
        ExternalEffectStatus? externalEffect,
        EvidenceReference? basis)
    {
        TaskId = taskId;
        ExecutionAttemptId = executionAttemptId;
        Classification = classification;
        _produced = produced is null ? ImmutableArray<ProducedReference>.Empty : [.. produced];
        ExternalEffect = externalEffect;
        Basis = basis;
    }

    /// <summary>The Task whose attempt this result describes.</summary>
    public TaskId TaskId { get; }

    /// <summary>The one Task Execution Attempt this result describes.</summary>
    public ExecutionAttemptId ExecutionAttemptId { get; }

    /// <summary>Null for a success; otherwise the failure class (including Unknown Outcome).</summary>
    public FailureClass? Classification { get; }

    public ImmutableArray<ProducedReference> ProducedReferences => _produced;

    /// <summary>Null when not applicable.</summary>
    public ExternalEffectStatus? ExternalEffect { get; }

    /// <summary>
    /// An optional opaque reference to the known execution evidence the application layer built this result from.
    /// Core carries it without inspecting or verifying it.
    /// </summary>
    public EvidenceReference? Basis { get; }

    public bool IsSuccess => Classification is null;

    public bool IsUnknownOutcome => Classification is not null && ReferenceEquals(Classification, FailureClass.UnknownOutcome);

    public bool IsKnownFailure => Classification is { IsKnownFailure: true };

    public static TaskExecutionResult Success(
        TaskId taskId,
        ExecutionAttemptId executionAttemptId,
        IEnumerable<ProducedReference>? produced = null,
        ExternalEffectStatus? externalEffect = null,
        EvidenceReference? basis = null)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        ArgumentNullException.ThrowIfNull(executionAttemptId);
        return new TaskExecutionResult(taskId, executionAttemptId, null, produced, externalEffect, basis);
    }

    public static TaskExecutionResult Classified(
        TaskId taskId,
        ExecutionAttemptId executionAttemptId,
        FailureClass failureClass,
        IEnumerable<ProducedReference>? produced = null,
        ExternalEffectStatus? externalEffect = null,
        EvidenceReference? basis = null)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        ArgumentNullException.ThrowIfNull(executionAttemptId);
        ArgumentNullException.ThrowIfNull(failureClass);
        if (!FailureClass.IsCanonical(failureClass))
        {
            throw new ArgumentException("The failure class must be one of the four frozen classes.", nameof(failureClass));
        }

        return new TaskExecutionResult(taskId, executionAttemptId, failureClass, produced, externalEffect, basis);
    }

    public bool Equals(TaskExecutionResult? other) =>
        other is not null
        && TaskId.Equals(other.TaskId)
        && ExecutionAttemptId.Equals(other.ExecutionAttemptId)
        && ReferenceEquals(Classification, other.Classification)
        && Equals(ExternalEffect, other.ExternalEffect)
        && Equals(Basis, other.Basis)
        && _produced.SequenceEqual(other._produced);

    public override int GetHashCode() => HashCode.Combine(TaskId, ExecutionAttemptId, Classification, ExternalEffect, Basis, _produced.Length);
}