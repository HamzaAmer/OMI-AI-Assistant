using System.Diagnostics.CodeAnalysis;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Reconciliation;

/// <summary>
/// The outcome of Outcome Reconciliation, supplied as explicit context. Core validates it
/// against the requested transition; it does not produce dispositions or run reconciliation.
/// </summary>
public sealed class ReconciliationDisposition
{
    private ReconciliationDisposition(string name, bool isResolving)
    {
        Name = name;
        IsResolving = isResolving;
    }

    public string Name { get; }

    /// <summary>False only for Unresolved: the Task stays WAITING.</summary>
    public bool IsResolving { get; }

    public static readonly ReconciliationDisposition ConfirmedPreviousSuccess = new("CONFIRMED_PREVIOUS_SUCCESS", true);
    public static readonly ReconciliationDisposition SafeFurtherExecution = new("SAFE_FURTHER_EXECUTION", true);
    public static readonly ReconciliationDisposition TerminalUnrecoverableResult = new("TERMINAL_UNRECOVERABLE_RESULT", true);
    public static readonly ReconciliationDisposition Unresolved = new("UNRESOLVED", false);

    public static IReadOnlyList<ReconciliationDisposition> All { get; } =
        [ConfirmedPreviousSuccess, SafeFurtherExecution, TerminalUnrecoverableResult, Unresolved];

    public static bool IsCanonical([NotNullWhen(true)] ReconciliationDisposition? disposition) =>
        disposition is not null && All.Any(candidate => ReferenceEquals(candidate, disposition));

    public override string ToString() => Name;
}

/// <summary>A Reconciliation Disposition together with the evidence that establishes it.</summary>
public sealed record ReconciliationDispositionEvidence(ReconciliationDisposition Disposition, EvidenceReference Reference);