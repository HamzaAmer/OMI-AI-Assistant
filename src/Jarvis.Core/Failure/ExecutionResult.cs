using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Failure;

/// <summary>An opaque reference to something an execution produced (a reference or artifact).</summary>
public sealed record ProducedReference
{
    private ProducedReference(string value) => Value = value;

    public string Value { get; }

    public static ProducedReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ProducedReference? result)
    {
        result = IdentityValue.IsValid(value) ? new ProducedReference(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>
/// The external-effect status of an execution, where applicable. The frozen text defines no values, so this is an
/// opaque validated token that Core carries without interpreting.
/// </summary>
public sealed record ExternalEffectStatus
{
    private ExternalEffectStatus(string value) => Value = value;

    public string Value { get; }

    public static ExternalEffectStatus Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ExternalEffectStatus? result)
    {
        result = IdentityValue.IsValid(value) ? new ExternalEffectStatus(value) : null;
        return result is not null;
    }

    public override string ToString() => Value;
}

/// <summary>
/// The known work/effect result of an Operation Attempt: success or a failure classification (which may be
/// Unknown Outcome), plus produced references and an external-effect status where applicable.
/// It holds typed references only, never free text, so it cannot carry private chain-of-thought.
/// An Execution Result is distinct from Attempt Termination: the result says what happened to the work, the
/// termination says why a Task Execution Attempt stopped, and an attempt may stop with no result at all.
/// The result has no link to Task state and the two are never converted into each other.
/// </summary>
public sealed record ExecutionResult
{
    private readonly ImmutableArray<ProducedReference> _produced;

    private ExecutionResult(FailureClass? classification, IEnumerable<ProducedReference>? produced, ExternalEffectStatus? externalEffect)
    {
        Classification = classification;
        _produced = produced is null ? ImmutableArray<ProducedReference>.Empty : [.. produced];
        ExternalEffect = externalEffect;
    }

    /// <summary>Null for a success; otherwise the failure class (including Unknown Outcome).</summary>
    public FailureClass? Classification { get; }

    public ImmutableArray<ProducedReference> ProducedReferences => _produced;

    /// <summary>Null when not applicable.</summary>
    public ExternalEffectStatus? ExternalEffect { get; }

    public bool IsSuccess => Classification is null;

    /// <summary>True for Unknown Outcome, which is neither a success nor a known failure.</summary>
    public bool IsUnknownOutcome => Classification is not null && ReferenceEquals(Classification, FailureClass.UnknownOutcome);

    /// <summary>True for Transient, Policy and Permanent failures.</summary>
    public bool IsKnownFailure => Classification is { IsKnownFailure: true };

    public static ExecutionResult Success(IEnumerable<ProducedReference>? produced = null, ExternalEffectStatus? externalEffect = null) =>
        new(null, produced, externalEffect);

    public static ExecutionResult Classified(FailureClass failureClass, IEnumerable<ProducedReference>? produced = null, ExternalEffectStatus? externalEffect = null)
    {
        ArgumentNullException.ThrowIfNull(failureClass);
        if (!FailureClass.IsCanonical(failureClass))
        {
            throw new ArgumentException("The failure class must be one of the four frozen classes.", nameof(failureClass));
        }

        return new ExecutionResult(failureClass, produced, externalEffect);
    }

    public bool Equals(ExecutionResult? other) =>
        other is not null
        && ReferenceEquals(Classification, other.Classification)
        && Equals(ExternalEffect, other.ExternalEffect)
        && _produced.SequenceEqual(other._produced);

    public override int GetHashCode() => HashCode.Combine(Classification, ExternalEffect, _produced.Length);
}