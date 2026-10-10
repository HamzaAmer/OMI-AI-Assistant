using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;

namespace Jarvis.Application.Ports;

/// <summary>The result of materializing the payload for a Core fact.</summary>
public abstract record EventPayloadResult
{
    private protected EventPayloadResult()
    {
    }

    /// <summary>The real envelope payload for the fact.</summary>
    public sealed record Materialized(EnvelopePayload Payload) : EventPayloadResult;

    /// <summary>The payload could not be produced. No envelope is built for the fact.</summary>
    public sealed record Failed : EventPayloadResult;
}

/// <summary>
/// Event Payload Port: turns a Core fact into the <see cref="EnvelopePayload"/> that its envelope carries. Core facts are
/// transport-neutral, so what the payload contains, how it is encoded and whether it is inline or stored by reference are
/// decided by an implementation, not here. No format, encoding or storage is chosen, and there is no implementation yet.
/// </summary>
public interface IEventPayloadMaterializer
{
    Task<EventPayloadResult> MaterializeAsync(CoreFact fact, CancellationToken cancellationToken = default);
}
