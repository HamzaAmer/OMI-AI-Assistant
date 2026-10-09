using System.Collections.Immutable;
using Jarvis.Core.Contracts;

namespace Jarvis.Core.Tests;

public sealed class PayloadImmutabilityTests
{
    [Fact]
    public void Inline_content_is_an_immutable_value_and_no_backing_memory_is_exposed()
    {
        Assert.Equal(typeof(ImmutableArray<byte>), typeof(EnvelopePayload).GetProperty(nameof(EnvelopePayload.InlineContent))!.PropertyType);

        // Nothing the payload returns or exposes can reach a mutable buffer.
        Type[] mutable = [typeof(byte[]), typeof(Memory<byte>), typeof(ReadOnlyMemory<byte>), typeof(Span<byte>), typeof(List<byte>)];
        var exposed = typeof(EnvelopePayload).GetProperties().Select(p => p.PropertyType)
            .Concat(typeof(EnvelopePayload).GetMethods().Select(m => m.ReturnType));

        Assert.All(exposed, type => Assert.DoesNotContain(type, mutable));
    }

    [Fact]
    public void Changing_a_copy_of_the_content_never_changes_the_payload()
    {
        var payload = EnvelopePayload.Inline([1, 2, 3]);

        var copy = payload.InlineContent.ToArray();
        copy[0] = 99;

        Assert.Equal<byte>([1, 2, 3], payload.InlineContent.ToArray());
        Assert.Equal(EnvelopePayload.Inline([1, 2, 3]), payload);
    }

    [Fact]
    public void The_callers_buffer_is_copied_on_creation()
    {
        byte[] buffer = [1, 2, 3];
        var payload = EnvelopePayload.Inline(buffer);

        buffer[0] = 99;
        buffer[2] = 77;

        Assert.Equal<byte>([1, 2, 3], payload.InlineContent.ToArray());
    }

    [Fact]
    public void A_reference_payload_has_empty_inline_content_and_an_inline_payload_has_no_reference()
    {
        var reference = EnvelopePayload.ReferenceTo(PayloadReference.Create("domain-content-1"));
        var inline = EnvelopePayload.Inline([]);

        Assert.True(reference.InlineContent.IsEmpty);
        Assert.False(reference.InlineContent.IsDefault);
        Assert.Null(inline.Reference);
        Assert.True(inline.InlineContent.IsEmpty);
        Assert.NotEqual(inline, reference);
    }
}