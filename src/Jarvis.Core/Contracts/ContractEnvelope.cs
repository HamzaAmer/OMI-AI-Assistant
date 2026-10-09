using Jarvis.Core.Identity;

namespace Jarvis.Core.Contracts;

/// <summary>
/// The canonical contract envelope: exactly the fields the frozen CORE-CONTRACTS capability list names, and no others.
/// Core owns envelope semantics; the payload semantics belong to the contract type's domain.
/// Members are nullable so that an envelope received from outside can be represented and then judged by
/// <see cref="ContractValidator"/>, which reports missing fields as structured violations.
/// Correlation (the broader context) and causation (the immediately preceding operation or Event) are separate
/// members of separate types. There is no extension bag: unknown fields carry no inferred semantics.
/// </summary>
public sealed record ContractEnvelope(
    ContractType? ContractType,
    ContractVersion? ContractVersion,
    MessageId? Id,
    Timestamp? Timestamp,
    ActorIdentity? Actor,
    PrincipalId? InitiatingPrincipal,
    TaskId? Task,
    OperationId? Operation,
    CorrelationId? Correlation,
    CausationId? Causation,
    EnvironmentReference? Environment,
    EnvelopePayload? Payload);