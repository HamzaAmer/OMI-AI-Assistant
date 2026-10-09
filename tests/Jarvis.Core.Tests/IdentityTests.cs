using Jarvis.Core.Identity;

namespace Jarvis.Core.Tests;

public sealed class IdentityTests
{
    public static TheoryData<string?> InvalidValues() => new() { null, "", " ", "\t", "  \n " };

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public void Invalid_values_are_rejected_by_every_identity_kind(string? value)
    {
        Assert.False(TaskId.TryCreate(value, out var task));
        Assert.Null(task);
        Assert.False(ExecutionAttemptId.TryCreate(value, out var attempt));
        Assert.Null(attempt);
        Assert.False(ExecutorReference.TryCreate(value, out var executor));
        Assert.Null(executor);
        Assert.False(EvidenceReference.TryCreate(value, out var evidence));
        Assert.Null(evidence);
    }

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public void Create_throws_for_invalid_values(string? value)
    {
        Assert.Throws<ArgumentException>(() => TaskId.Create(value!));
        Assert.Throws<ArgumentException>(() => ExecutionAttemptId.Create(value!));
        Assert.Throws<ArgumentException>(() => ExecutorReference.Create(value!));
        Assert.Throws<ArgumentException>(() => EvidenceReference.Create(value!));
    }

    [Fact]
    public void Valid_values_are_accepted_and_compared_by_value()
    {
        Assert.True(TaskId.TryCreate("t-1", out var first));
        var second = TaskId.Create("t-1");
        Assert.Equal(first, second);
        Assert.Equal("t-1", second.Value);
        Assert.Equal("t-1", second.ToString());
        Assert.NotEqual(TaskId.Create("t-2"), second);
    }

    [Fact]
    public void Identity_kinds_are_distinct_unrelated_types()
    {
        Type[] kinds = [typeof(TaskId), typeof(ExecutionAttemptId), typeof(ExecutorReference), typeof(EvidenceReference)];
        Assert.Equal(kinds.Length, kinds.Distinct().Count());
        Assert.All(kinds, kind => Assert.Equal(typeof(object), kind.BaseType));

        // The same text in different kinds is not interchangeable.
        object task = TaskId.Create("same");
        object attempt = ExecutionAttemptId.Create("same");
        Assert.False(task.Equals(attempt));
    }

    [Fact]
    public void Identities_are_immutable_and_have_no_public_constructor()
    {
        Type[] kinds = [typeof(TaskId), typeof(ExecutionAttemptId), typeof(ExecutorReference), typeof(EvidenceReference)];
        foreach (var kind in kinds)
        {
            Assert.Empty(kind.GetConstructors());
            var value = kind.GetProperty("Value");
            Assert.NotNull(value);
            Assert.Null(value.SetMethod);
        }
    }
}