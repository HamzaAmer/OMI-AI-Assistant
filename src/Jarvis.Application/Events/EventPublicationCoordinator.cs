using System.Collections.Immutable;
using Jarvis.Application.Ports;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;

namespace Jarvis.Application.Events;

/// <summary>Envelopes whose message identities are already fixed. Publishing it again reuses the same identities.</summary>
public sealed record PreparedPublication(ImmutableArray<ContractEnvelope> Envelopes);

/// <summary>The result of preparing a batch of facts: either every envelope is ready, or none is.</summary>
public abstract record PublicationPreparation
{
    private protected PublicationPreparation()
    {
    }

    public sealed record Ready(PreparedPublication Prepared) : PublicationPreparation;

    /// <summary>The payload of the fact at <see cref="FactIndex"/> could not be materialized, so the whole batch is withheld.</summary>
    public sealed record MaterializationFailed(int FactIndex) : PublicationPreparation;
}

/// <summary>The explicit outcome of publishing. No case changes any Task state.</summary>
public abstract record EventPublicationResult
{
    private protected EventPublicationResult()
    {
    }

    /// <summary>Every envelope was accepted for publication, in order. No delivery guarantee is implied.</summary>
    public sealed record Published(PreparedPublication Prepared) : EventPublicationResult;

    /// <summary>
    /// Publication stopped at the first failure. <see cref="Unpublished"/> holds the envelopes not known to be accepted, starting
    /// with the one that failed, with their original identities, so a retry may be duplicated but never re-identified.
    /// </summary>
    public sealed record Failed(PreparedPublication Unpublished, int PublishedCount) : EventPublicationResult;

    /// <summary>A payload could not be materialized, so no envelope of the batch was built or published.</summary>
    public sealed record MaterializationFailed(int FactIndex) : EventPublicationResult;
}

/// <summary>
/// Core facts -> payloads -> contract envelopes -> <see cref="IEventPublisher"/>, in the order the facts were produced. Payloads come
/// only from the payload port; if any payload of a batch cannot be produced, nothing from the batch is built or published. Each
/// fact gets its own fresh message identity exactly once, when the batch is prepared; retrying a publication uses the prepared
/// envelopes, so identities are never regenerated. It implements no bus and promises no exactly-once delivery.
/// </summary>
public sealed class EventPublicationCoordinator(IIdentityGenerator identities, IEventPayloadMaterializer payloads, IEventPublisher publisher)
{
    public async Task<PublicationPreparation> PrepareAsync(
        IEnumerable<CoreFact> facts, FactPublicationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(context);
        var ordered = facts.ToList();

        // Materialize everything first: identities are minted and envelopes built only once the whole batch has a payload.
        var materialized = new List<EnvelopePayload>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            EventPayloadResult result;
            try
            {
                result = await payloads.MaterializeAsync(ordered[i], cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return new PublicationPreparation.MaterializationFailed(i);
            }

            if (result is not EventPayloadResult.Materialized ok)
            {
                return new PublicationPreparation.MaterializationFailed(i);
            }

            materialized.Add(ok.Payload);
        }

        return new PublicationPreparation.Ready(new PreparedPublication(
            [.. ordered.Select((fact, i) => CoreFactEnvelopeMapper.Map(fact, identities.NewMessageId(), context, materialized[i]))]));
    }

    public async Task<EventPublicationResult> PublishAsync(PreparedPublication prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        for (var i = 0; i < prepared.Envelopes.Length; i++)
        {
            try
            {
                await publisher.PublishAsync(prepared.Envelopes[i], cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return new EventPublicationResult.Failed(new PreparedPublication(prepared.Envelopes[i..]), i);
            }
        }

        return new EventPublicationResult.Published(prepared);
    }

    /// <summary>Prepares and publishes a batch. Nothing is published unless every payload was materialized.</summary>
    public async Task<EventPublicationResult> PublishFactsAsync(
        IEnumerable<CoreFact> facts, FactPublicationContext context, CancellationToken cancellationToken = default) =>
        await PrepareAsync(facts, context, cancellationToken) switch
        {
            PublicationPreparation.Ready ready => await PublishAsync(ready.Prepared, cancellationToken),
            PublicationPreparation.MaterializationFailed failed => new EventPublicationResult.MaterializationFailed(failed.FactIndex),
            _ => throw new InvalidOperationException("Unknown preparation result."),
        };
}
