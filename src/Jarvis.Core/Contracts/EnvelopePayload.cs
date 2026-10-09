using System.Collections.Immutable;

namespace Jarvis.Core.Contracts;

/// <summary>
/// The payload boundary of an envelope: either opaque inline content or a reference to domain-specific content.
/// Core never interprets either; the contract type's domain owns payload semantics. No serialization format is implied.
/// </summary>
public sealed record EnvelopePayload
{
    private readonly ImmutableArray<byte> _content;

    private EnvelopePayload(ImmutableArray<byte> content, PayloadReference? reference)
    {
        _content = content;
        Reference = reference;
    }

    /// <summary>The referenced content, or null for inline content.</summary>
    public PayloadReference? Reference { get; }

    public bool IsInline => Reference is null;

    public bool IsReference => Reference is not null;

    /// <summary>The opaque inline content (empty for a reference). An immutable value: no mutable backing memory is exposed.</summary>
    public ImmutableArray<byte> InlineContent => _content.IsDefault ? ImmutableArray<byte>.Empty : _content;

    /// <summary>Copies the supplied content, so later changes to the caller's buffer cannot alter the payload.</summary>
    public static EnvelopePayload Inline(ReadOnlySpan<byte> content) => new(ImmutableArray.Create(content), null);

    public static EnvelopePayload ReferenceTo(PayloadReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return new EnvelopePayload(ImmutableArray<byte>.Empty, reference);
    }

    public bool Equals(EnvelopePayload? other) =>
        other is not null
        && Equals(Reference, other.Reference)
        && InlineContent.SequenceEqual(other.InlineContent);

    public override int GetHashCode() => HashCode.Combine(Reference, InlineContent.Length);
}