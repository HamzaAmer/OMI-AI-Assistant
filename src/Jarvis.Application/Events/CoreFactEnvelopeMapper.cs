using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Application.Events;

/// <summary>
/// Maps a Core fact to a Core <see cref="ContractEnvelope"/>. Pure and deterministic: the message identity and the context are
/// supplied, the envelope time is the fact's own authoritative time, the payload is the one the payload port produced, and the
/// contract type and version depend only on the kind of fact. No serialization, transport or broker is involved, and Core facts
/// are not changed to make mapping easier.
/// </summary>
public static class CoreFactEnvelopeMapper
{
    /// <summary>The explicit version every fact contract has today.</summary>
    public static ContractVersion Version { get; } = ContractVersion.Create("1");

    private static readonly (Type Fact, string Type, bool HasOperation)[] Table =
    [
        (typeof(TaskCreated), "core.task.created", false),
        (typeof(TaskStateChanged), "core.task.state-changed", false),
        (typeof(ExecutionAttemptStarted), "core.task.execution-attempt-started", false),
        (typeof(ExecutionAttemptEnded), "core.task.execution-attempt-ended", false),
        (typeof(ExecutorHandoffRecorded), "core.task.executor-handoff-recorded", false),
        (typeof(ControlActionAccepted), "core.task.control-action-accepted", false),
        (typeof(OperationRegistered), "core.operation.registered", true),
        (typeof(OperationAttemptStarted), "core.operation.attempt-started", true),
        (typeof(OperationAttemptConcluded), "core.operation.attempt-concluded", true),
        (typeof(UnknownOutcomeRecorded), "core.operation.unknown-outcome-recorded", true),
        (typeof(OutcomeReconciliationRecorded), "core.operation.outcome-reconciliation-recorded", true),
    ];

    /// <summary>The Core fact types this mapper supports.</summary>
    public static IReadOnlyList<Type> SupportedFacts { get; } = [.. Table.Select(row => row.Fact)];

    /// <summary>The contract definitions the mapped envelopes conform to, for use with <see cref="ContractValidator"/>.</summary>
    public static IReadOnlyList<ContractDefinition> Definitions { get; } =
        [.. Table.Select(row => new ContractDefinition(ContractType.Create(row.Type), Version, RequiresTask: true, RequiresOperation: row.HasOperation))];

    public static ContractType ContractTypeOf(CoreFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);
        return ContractType.Create(Row(fact).Type);
    }

    public static ContractEnvelope Map(CoreFact fact, MessageId id, FactPublicationContext context, EnvelopePayload payload)
    {
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(payload);
        var row = Row(fact);
        OperationId? operation = fact switch
        {
            OperationRegistered f => f.OperationId,
            OperationAttemptStarted f => f.OperationId,
            OperationAttemptConcluded f => f.OperationId,
            UnknownOutcomeRecorded f => f.OperationId,
            OutcomeReconciliationRecorded f => f.OperationId,
            _ => null,
        };

        return new ContractEnvelope(
            ContractType.Create(row.Type),
            Version,
            id,
            fact.OccurredAt,
            context.Actor,
            context.InitiatingPrincipal,
            fact.TaskId,
            operation,
            context.Correlation,
            context.Causation,
            context.Environment,
            payload);
    }

    private static (Type Fact, string Type, bool HasOperation) Row(CoreFact fact) =>
        Table.FirstOrDefault(row => row.Fact == fact.GetType()) is { Fact: not null } found
            ? found
            : throw new ArgumentException($"Core fact {fact.GetType().Name} has no contract mapping.", nameof(fact));
}
