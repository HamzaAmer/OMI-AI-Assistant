using System.Diagnostics.CodeAnalysis;

namespace Jarvis.Core.Identity;

// The remaining frozen identities and references (CORE-CONTRACTS.md). Each is a distinct type so kinds
// cannot be confused; values are non-empty, non-whitespace and compared by value. Core validates them
// and never generates them; no identifier format is chosen.

/// <summary>Operation Identity: names one logical Operation (one Action intent within Task execution). Stable across legitimate retries; distinct from an Operation Attempt Identity.</summary>
public sealed record OperationId
{
    private OperationId(string value) => Value = value;

    public string Value { get; }

    public static OperationId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out OperationId? result)
    {
        result = IdentityValue.IsValid(value) ? new OperationId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Operation Attempt Identity: names one concrete try to execute a logical Operation. Every try has its own identity.</summary>
public sealed record OperationAttemptId
{
    private OperationAttemptId(string value) => Value = value;

    public string Value { get; }

    public static OperationAttemptId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out OperationAttemptId? result)
    {
        result = IdentityValue.IsValid(value) ? new OperationAttemptId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Event Identity: names one Event.</summary>
public sealed record EventId
{
    private EventId(string value) => Value = value;

    public string Value { get; }

    public static EventId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out EventId? result)
    {
        result = IdentityValue.IsValid(value) ? new EventId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Correlation Identity: groups related activity in the same broader interaction, workflow or execution context. Distinct from causation.</summary>
public sealed record CorrelationId
{
    private CorrelationId(string value) => Value = value;

    public string Value { get; }

    public static CorrelationId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out CorrelationId? result)
    {
        result = IdentityValue.IsValid(value) ? new CorrelationId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Causation Identity: identifies the immediately preceding operation or Event that caused the current one. Distinct from correlation.</summary>
public sealed record CausationId
{
    private CausationId(string value) => Value = value;

    public string Value { get; }

    public static CausationId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out CausationId? result)
    {
        result = IdentityValue.IsValid(value) ? new CausationId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>The identity of one envelope: the message/event/request identity carried by every contract envelope. Distinct from Event Identity, which names an Event.</summary>
public sealed record MessageId
{
    private MessageId(string value) => Value = value;

    public string Value { get; }

    public static MessageId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out MessageId? result)
    {
        result = IdentityValue.IsValid(value) ? new MessageId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Principal Identity: names a principal that holds authority.</summary>
public sealed record PrincipalId
{
    private PrincipalId(string value) => Value = value;

    public string Value { get; }

    public static PrincipalId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out PrincipalId? result)
    {
        result = IdentityValue.IsValid(value) ? new PrincipalId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Agent Identity: names a specific Agent.</summary>
public sealed record AgentId
{
    private AgentId(string value) => Value = value;

    public string Value { get; }

    public static AgentId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out AgentId? result)
    {
        result = IdentityValue.IsValid(value) ? new AgentId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Service Identity: names a specific platform service.</summary>
public sealed record ServiceId
{
    private ServiceId(string value) => Value = value;

    public string Value { get; }

    public static ServiceId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ServiceId? result)
    {
        result = IdentityValue.IsValid(value) ? new ServiceId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>External System Identity: names a specific external system reached through an Adapter.</summary>
public sealed record ExternalSystemId
{
    private ExternalSystemId(string value) => Value = value;

    public string Value { get; }

    public static ExternalSystemId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ExternalSystemId? result)
    {
        result = IdentityValue.IsValid(value) ? new ExternalSystemId(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Capability Reference: names a Capability definition.</summary>
public sealed record CapabilityReference
{
    private CapabilityReference(string value) => Value = value;

    public string Value { get; }

    public static CapabilityReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out CapabilityReference? result)
    {
        result = IdentityValue.IsValid(value) ? new CapabilityReference(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Resource Reference: names a resource an operation targets.</summary>
public sealed record ResourceReference
{
    private ResourceReference(string value) => Value = value;

    public string Value { get; }

    public static ResourceReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ResourceReference? result)
    {
        result = IdentityValue.IsValid(value) ? new ResourceReference(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Policy Reference: names a policy relied on as evidence. Evidence, never standing permission.</summary>
public sealed record PolicyReference
{
    private PolicyReference(string value) => Value = value;

    public string Value { get; }

    public static PolicyReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out PolicyReference? result)
    {
        result = IdentityValue.IsValid(value) ? new PolicyReference(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Approval Reference: names an approval relied on as evidence. Evidence, never standing permission.</summary>
public sealed record ApprovalReference
{
    private ApprovalReference(string value) => Value = value;

    public string Value { get; }

    public static ApprovalReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ApprovalReference? result)
    {
        result = IdentityValue.IsValid(value) ? new ApprovalReference(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Delegation Reference: names a delegation relied on as evidence. Evidence, never standing permission.</summary>
public sealed record DelegationReference
{
    private DelegationReference(string value) => Value = value;

    public string Value { get; }

    public static DelegationReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out DelegationReference? result)
    {
        result = IdentityValue.IsValid(value) ? new DelegationReference(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Environment Reference: names an environment such as Demo or Live. Never inferred.</summary>
public sealed record EnvironmentReference
{
    private EnvironmentReference(string value) => Value = value;

    public string Value { get; }

    public static EnvironmentReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out EnvironmentReference? result)
    {
        result = IdentityValue.IsValid(value) ? new EnvironmentReference(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}
