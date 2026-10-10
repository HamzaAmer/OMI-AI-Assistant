using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.TaskControl;

/// <summary>
/// A request to PAUSE, RESUME or CANCEL a Task. It names the command, never a target state, and it carries no authorization,
/// no timestamp and no evidence: the service obtains each of them itself from its trusted sources.
/// </summary>
public sealed record TaskControlRequest(
    TaskId TaskId,
    ControlCommand Command,
    ActorIdentity Actor,
    PrincipalId InitiatingPrincipal)
{
    /// <summary>The broader interaction this request belongs to. When absent, the service establishes a new one.</summary>
    public CorrelationId? Correlation { get; init; }

    /// <summary>The identity of the immediately triggering message or request, when one exists. Never a substitute for correlation.</summary>
    public CausationId? Causation { get; init; }
}