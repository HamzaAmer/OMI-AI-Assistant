using Omi.Core.Contracts;
using Omi.Core.Identity;

namespace Omi.Application.Events;

/// <summary>
/// What the application workflow knows that a Core fact does not: who acted, in which broader interaction (correlation), what
/// immediately triggered the change (causation, when something did) and where it happened. Correlation and causation are
/// separate on purpose and are never substituted for one another.
/// </summary>
public sealed record FactPublicationContext(
    ActorIdentity Actor,
    PrincipalId? InitiatingPrincipal,
    CorrelationId Correlation,
    CausationId? Causation,
    EnvironmentReference Environment);
