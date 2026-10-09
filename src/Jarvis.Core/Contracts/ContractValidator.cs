using System.Collections.Immutable;

namespace Jarvis.Core.Contracts;

/// <summary>The outcome of validating an envelope. Only Core can construct one.</summary>
public abstract record EnvelopeDecision
{
    private protected EnvelopeDecision()
    {
    }

    public abstract bool IsAccepted { get; }
}

/// <summary>The envelope is complete and its type and explicit version are supported.</summary>
public sealed record EnvelopeAccepted : EnvelopeDecision
{
    internal EnvelopeAccepted(ContractEnvelope envelope, ContractDefinition definition)
    {
        Envelope = envelope;
        Definition = definition;
    }

    public ContractEnvelope Envelope { get; }

    /// <summary>The supported definition the envelope was validated against.</summary>
    public ContractDefinition Definition { get; }

    public override bool IsAccepted => true;
}

/// <summary>The envelope was refused for the listed reasons; nothing was changed.</summary>
public sealed record EnvelopeRejected : EnvelopeDecision
{
    internal EnvelopeRejected(IEnumerable<ContractViolation> violations) => Violations = [.. violations];

    public ImmutableArray<ContractViolation> Violations { get; }

    public ContractViolationCategory PrimaryCategory => Violations[0].Category;

    public override bool IsAccepted => false;

    public bool Equals(EnvelopeRejected? other) => other is not null && Violations.SequenceEqual(other.Violations);

    public override int GetHashCode() => HashCode.Combine(Violations.Length, Violations.IsDefaultOrEmpty ? 0 : Violations[0].GetHashCode());
}

/// <summary>
/// Validates an envelope against the contract definitions the caller supports. Deterministic and free of I/O:
/// the supported definitions are an explicit input, and a version is supported only if it is explicitly listed.
/// </summary>
public static class ContractValidator
{
    public static EnvelopeDecision Validate(ContractEnvelope envelope, IEnumerable<ContractDefinition> supported)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(supported);

        var violations = new List<ContractViolation>();

        void Require(bool present, string rule)
        {
            if (!present)
            {
                violations.Add(new ContractViolation(ContractViolationCategory.MissingRequiredField, rule));
            }
        }

        Require(envelope.ContractType is not null, "envelope.contractType.missing");
        Require(envelope.ContractVersion is not null, "envelope.contractVersion.missing");
        Require(envelope.Id is not null, "envelope.id.missing");
        Require(envelope.Timestamp is not null, "envelope.timestamp.missing");
        Require(envelope.Actor is not null, "envelope.actor.missing");
        Require(envelope.Correlation is not null, "envelope.correlation.missing");
        Require(envelope.Environment is not null, "envelope.environment.missing");
        Require(envelope.Payload is not null, "envelope.payload.missing");

        ContractDefinition? matched = null;
        if (envelope.ContractType is not null && envelope.ContractVersion is not null)
        {
            var sameType = supported.Where(definition => definition is not null && definition.Type == envelope.ContractType).ToList();
            if (sameType.Count == 0)
            {
                violations.Add(new ContractViolation(ContractViolationCategory.UnsupportedContractType, "contract.type.unsupported"));
            }
            else
            {
                matched = sameType.FirstOrDefault(definition => definition.Version == envelope.ContractVersion);
                if (matched is null)
                {
                    violations.Add(new ContractViolation(ContractViolationCategory.UnsupportedContractVersion, "contract.version.unsupported"));
                }
            }
        }

        if (matched is not null)
        {
            Require(!matched.RequiresInitiatingPrincipal || envelope.InitiatingPrincipal is not null, "envelope.initiatingPrincipal.missing");
            Require(!matched.RequiresTask || envelope.Task is not null, "envelope.task.missing");
            Require(!matched.RequiresOperation || envelope.Operation is not null, "envelope.operation.missing");
            Require(!matched.RequiresCausation || envelope.Causation is not null, "envelope.causation.missing");
        }

        return violations.Count > 0 || matched is null
            ? new EnvelopeRejected(violations)
            : new EnvelopeAccepted(envelope, matched);
    }
}