using System.Diagnostics.CodeAnalysis;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Contracts;

// Opaque, validated, value-compared tokens of the contract model. No type-name list, no version-numbering
// syntax and no ordering is defined here: Core compares them for equality only.

/// <summary>Names a kind of contract. Domains own the meaning of their contract types; Core only carries the name.</summary>
public sealed record ContractType
{
    private ContractType(string value) => Value = value;

    public string Value { get; }

    public static ContractType Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ContractType? result)
    {
        result = IdentityValue.IsValid(value) ? new ContractType(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>
/// The explicit version of a contract. Core defines no numbering syntax, ordering or compatibility
/// calculation: two versions are the same or they are not.
/// </summary>
public sealed record ContractVersion
{
    private ContractVersion(string value) => Value = value;

    public string Value { get; }

    public static ContractVersion Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ContractVersion? result)
    {
        result = IdentityValue.IsValid(value) ? new ContractVersion(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>An opaque reference to domain-specific content that the envelope does not carry inline.</summary>
public sealed record PayloadReference
{
    private PayloadReference(string value) => Value = value;

    public string Value { get; }

    public static PayloadReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out PayloadReference? result)
    {
        result = IdentityValue.IsValid(value) ? new PayloadReference(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}