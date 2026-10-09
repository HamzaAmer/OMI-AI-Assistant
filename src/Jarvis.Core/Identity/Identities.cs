using System.Diagnostics.CodeAnalysis;

namespace Jarvis.Core.Identity;

// Identity and reference primitives required by Slice 1.
// Each kind is a distinct type, so kinds cannot be confused. Core validates identities
// (non-empty, non-whitespace, immutable); it never generates them and chooses no format.

internal static class IdentityValue
{
    internal static bool IsValid([NotNullWhen(true)] string? value) => !string.IsNullOrWhiteSpace(value);

    internal static string Require(string? value, string paramName) =>
        IsValid(value)
            ? value
            : throw new ArgumentException("An identity value must be a non-empty, non-whitespace string.", paramName);
}

/// <summary>Task Identity: names a Task for its whole life.</summary>
public sealed record TaskId
{
    private TaskId(string value) => Value = value;

    public string Value { get; }

    public static TaskId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out TaskId? id)
    {
        id = IdentityValue.IsValid(value) ? new TaskId(value) : null;
        return id is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Execution Attempt Identity: names one Task Execution Attempt.</summary>
public sealed record ExecutionAttemptId
{
    private ExecutionAttemptId(string value) => Value = value;

    public string Value { get; }

    public static ExecutionAttemptId Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ExecutionAttemptId? id)
    {
        id = IdentityValue.IsValid(value) ? new ExecutionAttemptId(value) : null;
        return id is not null;
    }

    public override string ToString() => Value;
}

/// <summary>Reference to the Primary Task Executor of a RUNNING Task.</summary>
public sealed record ExecutorReference
{
    private ExecutorReference(string value) => Value = value;

    public string Value { get; }

    public static ExecutorReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out ExecutorReference? reference)
    {
        reference = IdentityValue.IsValid(value) ? new ExecutorReference(value) : null;
        return reference is not null;
    }

    public override string ToString() => Value;
}

/// <summary>
/// Opaque reference to evidence supplied in explicit context (cause, authorization context,
/// safe-boundary evidence, goal-complete evidence, and so on). Core checks presence, not truth.
/// </summary>
public sealed record EvidenceReference
{
    private EvidenceReference(string value) => Value = value;

    public string Value { get; }

    public static EvidenceReference Create(string value) => new(IdentityValue.Require(value, nameof(value)));

    public static bool TryCreate(string? value, [NotNullWhen(true)] out EvidenceReference? reference)
    {
        reference = IdentityValue.IsValid(value) ? new EvidenceReference(value) : null;
        return reference is not null;
    }

    public override string ToString() => Value;
}