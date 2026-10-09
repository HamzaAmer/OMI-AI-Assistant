using System.Reflection;
using Jarvis.Core.Contracts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Tests;

/// <summary>
/// Every identity and reference primitive: strong separation, value equality, rejection of invalid values.
/// Checked reflectively so a primitive added later cannot silently skip these rules.
/// </summary>
public sealed class ReferenceIdentityTests
{
    // The 17 identities/references named by the frozen CORE-CONTRACTS tables, mapped to their Core types.
    private static readonly Dictionary<string, Type> Frozen = new()
    {
        ["Principal Identity"] = typeof(PrincipalId),
        ["Agent Identity"] = typeof(AgentId),
        ["Service Identity"] = typeof(ServiceId),
        ["External System Identity"] = typeof(ExternalSystemId),
        ["Task Identity"] = typeof(TaskId),
        ["Execution Attempt Identity"] = typeof(ExecutionAttemptId),
        ["Operation Identity"] = typeof(OperationId),
        ["Operation Attempt Identity"] = typeof(OperationAttemptId),
        ["Event Identity"] = typeof(EventId),
        ["Correlation Identity"] = typeof(CorrelationId),
        ["Causation Identity"] = typeof(CausationId),
        ["Capability Reference"] = typeof(CapabilityReference),
        ["Resource Reference"] = typeof(ResourceReference),
        ["Policy Reference"] = typeof(PolicyReference),
        ["Approval Reference"] = typeof(ApprovalReference),
        ["Delegation Reference"] = typeof(DelegationReference),
        ["Environment Reference"] = typeof(EnvironmentReference),
    };

    // Helper and envelope primitives that are not in the frozen tables but are required by Slices 1 and 2.
    private static readonly Type[] Helpers =
    [
        typeof(ExecutorReference), typeof(EvidenceReference), typeof(MessageId),
        typeof(ContractType), typeof(ContractVersion), typeof(PayloadReference),
        typeof(ProducedReference), typeof(ExternalEffectStatus),
    ];

    private static IEnumerable<Type> AllValueTypes => Frozen.Values.Concat(Helpers);

    public static TheoryData<string> TypeNames()
    {
        var data = new TheoryData<string>();
        foreach (var type in Frozen.Values.Concat(Helpers))
        {
            data.Add(type.Name);
        }

        return data;
    }

    private static Type Resolve(string name) => AllValueTypes.Single(type => type.Name == name);

    private static object? TryCreate(Type type, string? value, out bool ok)
    {
        object?[] args = [value, null];
        ok = (bool)type.GetMethod("TryCreate")!.Invoke(null, args)!;
        return args[1];
    }

    private static object Create(Type type, string value) => type.GetMethod("Create")!.Invoke(null, [value])!;

    [Fact]
    public void Every_frozen_identity_and_reference_has_a_distinct_core_type()
    {
        Assert.Equal(17, Frozen.Count);
        Assert.Equal(17, Frozen.Values.Distinct().Count());
        Assert.All(Frozen.Values, type => Assert.Equal("Jarvis.Core.Identity", type.Namespace));
    }

    [Fact]
    public void The_identity_namespace_holds_exactly_the_frozen_primitives_plus_the_known_helpers()
    {
        var actual = typeof(TaskId).Assembly.GetExportedTypes()
            .Where(type => type.Namespace == "Jarvis.Core.Identity")
            .Select(type => type.Name)
            .Order(StringComparer.Ordinal);

        var expected = Frozen.Values.Select(type => type.Name)
            .Concat(["ExecutorReference", "EvidenceReference", "MessageId"])
            .Order(StringComparer.Ordinal);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [MemberData(nameof(TypeNames))]
    public void Invalid_values_are_rejected(string typeName)
    {
        var type = Resolve(typeName);

        string?[] invalid = [null, "", " ", "\t", "  \n "];
        foreach (var value in invalid)
        {
            Assert.Null(TryCreate(type, value, out var ok));
            Assert.False(ok);

            var failure = Assert.Throws<TargetInvocationException>(() => type.GetMethod("Create")!.Invoke(null, [value]));
            Assert.IsType<ArgumentException>(failure.InnerException);
        }
    }

    [Theory]
    [MemberData(nameof(TypeNames))]
    public void Valid_values_are_compared_by_value_and_keep_their_text(string typeName)
    {
        var type = Resolve(typeName);
        var first = Create(type, "same-value");
        var second = Create(type, "same-value");
        var other = Create(type, "other-value");

        Assert.NotSame(first, second);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, other);
        Assert.Equal("same-value", first.ToString());
        Assert.Equal("same-value", type.GetProperty("Value")!.GetValue(first));

        var created = TryCreate(type, "same-value", out var ok);
        Assert.True(ok);
        Assert.Equal(first, created);
    }

    [Theory]
    [MemberData(nameof(TypeNames))]
    public void Each_primitive_is_sealed_immutable_unconstructible_and_unrelated_to_the_others(string typeName)
    {
        var type = Resolve(typeName);

        Assert.True(type.IsSealed);
        Assert.Equal(typeof(object), type.BaseType);
        Assert.Empty(type.GetConstructors());
        Assert.All(type.GetProperties(), property => Assert.Null(property.SetMethod));
    }

    [Fact]
    public void The_same_text_in_different_kinds_is_never_equal()
    {
        var instances = AllValueTypes.Select(type => (type.Name, Value: Create(type, "shared-text"))).ToList();

        foreach (var left in instances)
        {
            foreach (var right in instances.Where(candidate => candidate.Name != left.Name))
            {
                Assert.False(left.Value.Equals(right.Value), $"{left.Name} equals {right.Name}");
            }
        }

        // One set holds one of each kind: nothing collapses.
        Assert.Equal(instances.Count, instances.Select(i => i.Value).Distinct().Count());
    }

    [Fact]
    public void Operation_and_operation_attempt_and_the_two_attempt_kinds_are_not_interchangeable()
    {
        object operation = OperationId.Create("x");
        object operationAttempt = OperationAttemptId.Create("x");
        object executionAttempt = ExecutionAttemptId.Create("x");
        object task = TaskId.Create("x");
        object ev = EventId.Create("x");

        object[] all = [operation, operationAttempt, executionAttempt, task, ev];
        Assert.Equal(all.Length, all.Distinct().Count());
    }

    [Fact]
    public void Core_generates_no_identities()
    {
        var methods = AllValueTypes
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(method => !method.IsSpecialName)
            .Select(method => method.Name)
            .Distinct()
            .Order(StringComparer.Ordinal);

        Assert.Equal(["Create", "TryCreate"], methods);
    }
}