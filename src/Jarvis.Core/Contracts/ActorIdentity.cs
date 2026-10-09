using Jarvis.Core.Identity;

namespace Jarvis.Core.Contracts;

/// <summary>Which kind of identity an actor is.</summary>
public enum ActorKind
{
    Principal,
    Agent,
    Service,
    ExternalSystem,
}

/// <summary>
/// The actor of an envelope: exactly one of a Principal, an Agent, a Service or an External System.
/// The four kinds stay distinct types; this value only says which one acts.
/// </summary>
public sealed record ActorIdentity
{
    private ActorIdentity(ActorKind kind, PrincipalId? principal, AgentId? agent, ServiceId? service, ExternalSystemId? externalSystem)
    {
        Kind = kind;
        Principal = principal;
        Agent = agent;
        Service = service;
        ExternalSystem = externalSystem;
    }

    public ActorKind Kind { get; }

    public PrincipalId? Principal { get; }

    public AgentId? Agent { get; }

    public ServiceId? Service { get; }

    public ExternalSystemId? ExternalSystem { get; }

    public static ActorIdentity ForPrincipal(PrincipalId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return new ActorIdentity(ActorKind.Principal, id, null, null, null);
    }

    public static ActorIdentity ForAgent(AgentId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return new ActorIdentity(ActorKind.Agent, null, id, null, null);
    }

    public static ActorIdentity ForService(ServiceId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return new ActorIdentity(ActorKind.Service, null, null, id, null);
    }

    public static ActorIdentity ForExternalSystem(ExternalSystemId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return new ActorIdentity(ActorKind.ExternalSystem, null, null, null, id);
    }
}