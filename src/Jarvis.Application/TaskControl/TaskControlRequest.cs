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
    PrincipalId InitiatingPrincipal);