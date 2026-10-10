using Jarvis.Core.Contracts;

namespace Jarvis.Application.Ports;

/// <summary>
/// Event Publication Port. The application layer asks for an already-created Core <see cref="ContractEnvelope"/> to be
/// published; the envelope should already have been judged by the contract validator. The port itself publishes nothing:
/// Core never publishes, and this contract assumes no Event Bus, broker, serialization or transport. A publication request
/// may be retried or duplicated, so the envelope's <see cref="ContractEnvelope.Id"/> (its message identity) is the stable
/// identity of what is published. Deduplication and idempotency are left to later design, and no delivery guarantee
/// (including exactly-once) is implied. The returned task completes when the request has been accepted for publication.
/// </summary>
public interface IEventPublisher
{
    Task PublishAsync(ContractEnvelope envelope, CancellationToken cancellationToken = default);
}