using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>
/// An opaque, Application-only reference to the immutable protected capability invocation of an Operation (what is to be done, to
/// what target, with which parameters). It exposes no representation and chooses no schema, serialization or storage. The same
/// OperationId always resolves to the same logical intended effect across retries; a materially changed target or parameters
/// need a new OperationId. Policy, Audit and the Capability Runtime all receive this exact reference.
/// </summary>
public abstract class CapabilityInvocationReference
{
    /// <summary>For implementations of the intent port to derive their own concrete reference.</summary>
    protected CapabilityInvocationReference()
    {
    }
}

/// <summary>The result of resolving an Operation's protected capability invocation.</summary>
public abstract record CapabilityIntentResult
{
    private protected CapabilityIntentResult()
    {
    }

    public sealed record Resolved(CapabilityInvocationReference Invocation) : CapabilityIntentResult;

    /// <summary>The Operation has no protected capability invocation.</summary>
    public sealed record NotConfigured : CapabilityIntentResult;

    public sealed record Unavailable : CapabilityIntentResult;
}

/// <summary>
/// Resolves the immutable protected capability invocation associated with an Operation. Callers of the application cannot supply
/// it. No implementation, schema or storage is chosen.
/// </summary>
public interface IOperationCapabilityIntentPort
{
    Task<CapabilityIntentResult> ResolveAsync(TaskId taskId, OperationId operationId, CancellationToken cancellationToken = default);
}
