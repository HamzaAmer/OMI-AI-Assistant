using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.Ports;

/// <summary>What the Policy Decision Port is asked about: one Task control command (PAUSE, RESUME or CANCEL) and nothing broader.</summary>
public sealed record TaskControlPolicyRequest(
    TaskId TaskId,
    ControlCommand Command,
    TaskState CurrentState,
    ActorIdentity Actor,
    PrincipalId InitiatingPrincipal,
    EvidenceReference AuditIntent);

/// <summary>
/// A policy decision about a Task control command. Deny-by-default: anything other than <see cref="Allow"/> means the command
/// is not submitted to Core. No policy reasoning or rule internals are exposed.
/// </summary>
public abstract record PolicyDecision
{
    private protected PolicyDecision()
    {
    }

    /// <summary>The command is allowed. <see cref="Authorization"/> is opaque evidence the application supplies to Core as control authorization.</summary>
    public sealed record Allow(EvidenceReference Authorization) : PolicyDecision;

    /// <summary>The command is not allowed.</summary>
    public sealed record Deny : PolicyDecision;

    /// <summary>No decision could be obtained. This fails closed, exactly like <see cref="Deny"/>.</summary>
    public sealed record Unavailable : PolicyDecision;
}

/// <summary>
/// Policy Decision Port for Task control actions only. The application layer calls it; Core never does, and Core is neither the
/// PDP nor the PEP. It holds no policy rules, and the evidence it returns is context for one decision, not standing permission.
/// </summary>
public interface IPolicyDecisionPort
{
    Task<PolicyDecision> DecideTaskControlAsync(TaskControlPolicyRequest request, CancellationToken cancellationToken = default);
}