using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>What the Policy Decision Port is asked about: one concrete protected capability execution try.</summary>
public sealed record CapabilityPolicyRequest(
    TaskId TaskId,
    OperationId OperationId,
    OperationAttemptId AttemptId,
    CapabilityInvocationReference Invocation,
    ActorIdentity Actor,
    PrincipalId InitiatingPrincipal,
    EvidenceReference AuditIntent);

/// <summary>
/// A policy decision about a protected capability execution try. Deny-by-default: anything other than <see cref="Allow"/> means
/// the Capability Runtime is not called. A Policy Engine outage never creates authority.
/// </summary>
public abstract record CapabilityPolicyDecision
{
    private protected CapabilityPolicyDecision()
    {
    }

    /// <summary>Authority exists for this try. The evidence reaches the Capability Runtime unchanged and is context, not standing permission.</summary>
    public sealed record Allow(EvidenceReference Authorization) : CapabilityPolicyDecision;

    /// <summary>The execution is definitively denied.</summary>
    public sealed record Deny : CapabilityPolicyDecision;

    /// <summary>No decision could be obtained. This is not a denial and creates no authority.</summary>
    public sealed record Unavailable : CapabilityPolicyDecision;
}

/// <summary>
/// Policy Decision Port (PDP) for protected capability execution only. The application layer calls it; Core never does. It is
/// separate from the Task control policy port. It holds no rules, and no Policy Engine implementation exists.
/// </summary>
public interface ICapabilityPolicyDecisionPort
{
    Task<CapabilityPolicyDecision> DecideAsync(CapabilityPolicyRequest request, CancellationToken cancellationToken = default);
}
