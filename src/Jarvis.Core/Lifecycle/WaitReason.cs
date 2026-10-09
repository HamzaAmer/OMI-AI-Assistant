using System.Diagnostics.CodeAnalysis;

namespace Jarvis.Core.Lifecycle;

/// <summary>
/// Why a WAITING Task is waiting. WAITING is one state; the reason is data, not a state, and the
/// frozen architecture treats the set of reasons as non-exhaustive. The built-ins below are
/// conveniences; any other valid identifier may be created without changing Core.
/// Only <see cref="OutcomeReconciliation"/> triggers reconciliation-specific rules; every other
/// reason, known or not, is an ordinary wait.
/// Reasons compare by value.
/// </summary>
public sealed record WaitReason
{
    private const string OutcomeReconciliationName = "OUTCOME_RECONCILIATION";

    private WaitReason(string name) => Name = name;

    public string Name { get; }

    public static readonly WaitReason Dependency = new("DEPENDENCY");
    public static readonly WaitReason ExternalEvent = new("EXTERNAL_EVENT");
    public static readonly WaitReason Approval = new("APPROVAL");
    public static readonly WaitReason HumanInput = new("HUMAN_INPUT");
    public static readonly WaitReason ScheduledTime = new("SCHEDULED_TIME");
    public static readonly WaitReason RetryDelay = new("RETRY_DELAY");
    public static readonly WaitReason ExternalSystemAvailability = new("EXTERNAL_SYSTEM_AVAILABILITY");
    public static readonly WaitReason OutcomeReconciliation = new(OutcomeReconciliationName);

    /// <summary>The built-in reasons. This is NOT the set of all valid reasons.</summary>
    public static IReadOnlyList<WaitReason> Known { get; } =
    [
        Dependency, ExternalEvent, Approval, HumanInput,
        ScheduledTime, RetryDelay, ExternalSystemAvailability, OutcomeReconciliation,
    ];

    /// <summary>True only for the Outcome Reconciliation reason.</summary>
    public bool IsOutcomeReconciliation => string.Equals(Name, OutcomeReconciliationName, StringComparison.Ordinal);

    /// <summary>
    /// A valid identifier is non-empty and contains no whitespace or control characters.
    /// Case-variants of a built-in name are rejected so that a look-alike cannot sidestep a built-in's rules.
    /// A built-in name returns the built-in instance.
    /// </summary>
    public static bool TryCreate(string? name, [NotNullWhen(true)] out WaitReason? reason)
    {
        reason = null;
        if (!IsValidName(name))
        {
            return false;
        }

        var known = Known.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
        if (known is not null)
        {
            reason = known;
            return true;
        }

        if (Known.Any(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        reason = new WaitReason(name);
        return true;
    }

    public static WaitReason Create(string name) =>
        TryCreate(name, out var reason)
            ? reason
            : throw new ArgumentException(
                "A wait reason must be a non-empty identifier without whitespace or control characters, and not a case-variant of a built-in reason.",
                nameof(name));

    /// <summary>False for null and for values that bypassed creation (for example a forged instance).</summary>
    public static bool IsValid([NotNullWhen(true)] WaitReason? reason) => reason is not null && IsValidName(reason.Name);

    private static bool IsValidName([NotNullWhen(true)] string? name) =>
        !string.IsNullOrEmpty(name) && name.All(character => !char.IsWhiteSpace(character) && !char.IsControl(character));

    public override string ToString() => Name;
}