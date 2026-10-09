using System.Reflection;
using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Tests;

public sealed class ContractEnvelopeTests
{
    private static readonly ContractType TaskEventType = ContractType.Create("task.event");
    private static readonly ContractVersion V1 = ContractVersion.Create("v1");
    private static readonly ContractVersion V2 = ContractVersion.Create("v2");

    private static ContractDefinition Definition(
        ContractVersion? version = null,
        bool initiatingPrincipal = false,
        bool task = false,
        bool operation = false,
        bool causation = false) =>
        new(TaskEventType, version ?? V1, initiatingPrincipal, task, operation, causation);

    private static ContractEnvelope Valid() => new(
        TaskEventType,
        V1,
        MessageId.Create("message-1"),
        new Timestamp(10),
        ActorIdentity.ForService(ServiceId.Create("task-service")),
        InitiatingPrincipal: null,
        Task: null,
        Operation: null,
        Correlation: CorrelationId.Create("correlation-1"),
        Causation: null,
        Environment: EnvironmentReference.Create("DEMO"),
        Payload: EnvelopePayload.ReferenceTo(PayloadReference.Create("payload-1")));

    private static EnvelopeRejected AssertRejected(EnvelopeDecision decision, ContractViolationCategory category, string? rule = null)
    {
        var rejected = Assert.IsType<EnvelopeRejected>(decision);
        Assert.False(rejected.IsAccepted);
        Assert.NotEmpty(rejected.Violations);
        Assert.Equal(category, rejected.PrimaryCategory);
        if (rule is not null)
        {
            Assert.Contains(rejected.Violations, v => v.Category == category && v.Rule == rule);
        }

        return rejected;
    }

    private static EnvelopeAccepted AssertAccepted(EnvelopeDecision decision)
    {
        var accepted = Assert.IsType<EnvelopeAccepted>(decision);
        Assert.True(accepted.IsAccepted);
        return accepted;
    }

    // ---- required fields -------------------------------------------------------------------------

    [Fact]
    public void A_complete_envelope_of_a_supported_contract_is_accepted()
    {
        var envelope = Valid();
        var accepted = AssertAccepted(ContractValidator.Validate(envelope, [Definition()]));

        Assert.Same(envelope, accepted.Envelope);
        Assert.Equal(Definition(), accepted.Definition);
    }

    public static TheoryData<string> RequiredFields() =>
        new() { "ContractType", "ContractVersion", "Id", "Timestamp", "Actor", "Correlation", "Environment", "Payload" };

    private static ContractEnvelope Without(ContractEnvelope envelope, string field) => field switch
    {
        "ContractType" => envelope with { ContractType = null },
        "ContractVersion" => envelope with { ContractVersion = null },
        "Id" => envelope with { Id = null },
        "Timestamp" => envelope with { Timestamp = null },
        "Actor" => envelope with { Actor = null },
        "Correlation" => envelope with { Correlation = null },
        "Environment" => envelope with { Environment = null },
        "Payload" => envelope with { Payload = null },
        _ => throw new ArgumentException(field),
    };

    private static string RuleFor(string field) => field switch
    {
        "ContractType" => "envelope.contractType.missing",
        "ContractVersion" => "envelope.contractVersion.missing",
        "Id" => "envelope.id.missing",
        "Timestamp" => "envelope.timestamp.missing",
        "Actor" => "envelope.actor.missing",
        "Correlation" => "envelope.correlation.missing",
        "Environment" => "envelope.environment.missing",
        "Payload" => "envelope.payload.missing",
        _ => throw new ArgumentException(field),
    };

    [Theory]
    [MemberData(nameof(RequiredFields))]
    public void Each_required_field_is_required(string field)
    {
        var decision = ContractValidator.Validate(Without(Valid(), field), [Definition()]);

        AssertRejected(decision, ContractViolationCategory.MissingRequiredField, RuleFor(field));
    }

    [Fact]
    public void The_where_applicable_fields_are_optional_unless_the_contract_requires_them()
    {
        var bare = Valid();
        Assert.Null(bare.InitiatingPrincipal);
        Assert.Null(bare.Task);
        Assert.Null(bare.Operation);
        Assert.Null(bare.Causation);
        AssertAccepted(ContractValidator.Validate(bare, [Definition()]));

        var full = bare with
        {
            InitiatingPrincipal = PrincipalId.Create("owner"),
            Task = TaskId.Create("task-1"),
            Operation = OperationId.Create("operation-1"),
            Causation = CausationId.Create("event-0"),
        };
        AssertAccepted(ContractValidator.Validate(full, [Definition()]));
    }

    public static TheoryData<string> ApplicableFields() => new() { "InitiatingPrincipal", "Task", "Operation", "Causation" };

    [Theory]
    [MemberData(nameof(ApplicableFields))]
    public void A_contract_can_require_an_applicable_field(string field)
    {
        var definition = Definition(
            initiatingPrincipal: field == "InitiatingPrincipal",
            task: field == "Task",
            operation: field == "Operation",
            causation: field == "Causation");
        var rule = field switch
        {
            "InitiatingPrincipal" => "envelope.initiatingPrincipal.missing",
            "Task" => "envelope.task.missing",
            "Operation" => "envelope.operation.missing",
            _ => "envelope.causation.missing",
        };

        AssertRejected(ContractValidator.Validate(Valid(), [definition]), ContractViolationCategory.MissingRequiredField, rule);

        var supplied = field switch
        {
            "InitiatingPrincipal" => Valid() with { InitiatingPrincipal = PrincipalId.Create("owner") },
            "Task" => Valid() with { Task = TaskId.Create("task-1") },
            "Operation" => Valid() with { Operation = OperationId.Create("operation-1") },
            _ => Valid() with { Causation = CausationId.Create("event-0") },
        };
        AssertAccepted(ContractValidator.Validate(supplied, [definition]));
    }

    [Fact]
    public void An_empty_envelope_reports_every_missing_required_field_in_a_stable_order()
    {
        var empty = new ContractEnvelope(null, null, null, null, null, null, null, null, null, null, null, null);

        var rejected = AssertRejected(ContractValidator.Validate(empty, [Definition()]), ContractViolationCategory.MissingRequiredField);

        Assert.Equal(
            [
                "envelope.contractType.missing", "envelope.contractVersion.missing", "envelope.id.missing",
                "envelope.timestamp.missing", "envelope.actor.missing", "envelope.correlation.missing",
                "envelope.environment.missing", "envelope.payload.missing",
            ],
            rejected.Violations.Select(v => v.Rule).ToArray());
    }

    // ---- explicit version ------------------------------------------------------------------------

    [Fact]
    public void The_version_is_explicit_and_never_defaulted()
    {
        var envelope = Valid() with { ContractVersion = null };

        var rejected = AssertRejected(ContractValidator.Validate(envelope, [Definition()]), ContractViolationCategory.MissingRequiredField, "envelope.contractVersion.missing");

        // A missing version is not reported as an unsupported one: nothing is guessed.
        Assert.DoesNotContain(rejected.Violations, v => v.Category == ContractViolationCategory.UnsupportedContractVersion);
    }

    [Fact]
    public void An_unsupported_version_is_a_structured_rejection()
    {
        var envelope = Valid() with { ContractVersion = V2 };

        var rejected = AssertRejected(ContractValidator.Validate(envelope, [Definition(V1)]), ContractViolationCategory.UnsupportedContractVersion, "contract.version.unsupported");

        Assert.Single(rejected.Violations);
    }

    [Fact]
    public void Each_explicitly_listed_version_is_supported_and_only_those()
    {
        ContractDefinition[] supported = [Definition(V1), Definition(V2)];

        AssertAccepted(ContractValidator.Validate(Valid() with { ContractVersion = V1 }, supported));
        AssertAccepted(ContractValidator.Validate(Valid() with { ContractVersion = V2 }, supported));
        AssertRejected(
            ContractValidator.Validate(Valid() with { ContractVersion = ContractVersion.Create("v3") }, supported),
            ContractViolationCategory.UnsupportedContractVersion);
    }

    [Fact]
    public void Versions_have_no_syntax_or_ordering_so_near_matches_are_unsupported()
    {
        foreach (var near in new[] { "V1", "v1.0", "v01", "1" })
        {
            AssertRejected(
                ContractValidator.Validate(Valid() with { ContractVersion = ContractVersion.Create(near) }, [Definition(V1)]),
                ContractViolationCategory.UnsupportedContractVersion);
        }

        Assert.DoesNotContain(typeof(ContractVersion).GetInterfaces(), i => i.Name.StartsWith("IComparable", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unknown_contract_type_is_distinct_from_an_unsupported_version()
    {
        var other = Valid() with { ContractType = ContractType.Create("something.else") };

        AssertRejected(ContractValidator.Validate(other, [Definition()]), ContractViolationCategory.UnsupportedContractType, "contract.type.unsupported");
        AssertRejected(ContractValidator.Validate(Valid(), []), ContractViolationCategory.UnsupportedContractType);
    }

    [Fact]
    public void A_version_of_one_contract_does_not_make_another_contract_supported()
    {
        var other = ContractType.Create("other.contract");
        ContractDefinition[] supported = [new(other, V1), new(TaskEventType, V2)];

        AssertRejected(ContractValidator.Validate(Valid(), supported), ContractViolationCategory.UnsupportedContractVersion);
    }

    // ---- correlation versus causation -----------------------------------------------------------

    [Fact]
    public void Correlation_and_causation_are_distinct_types_with_distinct_envelope_members()
    {
        Assert.NotEqual(typeof(CorrelationId), typeof(CausationId));
        Assert.False(CorrelationId.Create("x").Equals(CausationId.Create("x")));

        var envelope = Valid() with { Correlation = CorrelationId.Create("same"), Causation = CausationId.Create("same") };
        Assert.Equal("same", envelope.Correlation!.Value);
        Assert.Equal("same", envelope.Causation!.Value);
        AssertAccepted(ContractValidator.Validate(envelope, [Definition()]));
    }

    [Fact]
    public void Correlation_cannot_stand_in_for_causation_and_causation_cannot_stand_in_for_correlation()
    {
        var onlyCorrelation = Valid();
        AssertRejected(
            ContractValidator.Validate(onlyCorrelation, [Definition(causation: true)]),
            ContractViolationCategory.MissingRequiredField,
            "envelope.causation.missing");

        var onlyCausation = Valid() with { Correlation = null, Causation = CausationId.Create("event-b") };
        AssertRejected(
            ContractValidator.Validate(onlyCausation, [Definition()]),
            ContractViolationCategory.MissingRequiredField,
            "envelope.correlation.missing");
    }

    [Fact]
    public void A_user_goal_chain_shares_one_correlation_but_each_step_names_its_own_cause()
    {
        // User Goal -> Task A -> Event B -> Task C: all share a correlation; Task C's cause is Event B.
        var correlation = CorrelationId.Create("goal-1");
        var taskA = Valid() with { Correlation = correlation, Task = TaskId.Create("task-a") };
        var eventB = Valid() with { Correlation = correlation, Causation = CausationId.Create("task-a") };
        var taskC = Valid() with { Correlation = correlation, Task = TaskId.Create("task-c"), Causation = CausationId.Create("event-b") };

        Assert.Equal(taskA.Correlation, taskC.Correlation);
        Assert.Equal(eventB.Correlation, taskC.Correlation);
        Assert.NotEqual(eventB.Causation, taskC.Causation);
        Assert.Equal(CausationId.Create("event-b"), taskC.Causation);
        Assert.Null(taskA.Causation);

        Assert.All(new[] { taskA, eventB, taskC }, envelope => AssertAccepted(ContractValidator.Validate(envelope, [Definition()])));
    }

    // ---- actor, payload -------------------------------------------------------------------------

    [Fact]
    public void An_actor_is_exactly_one_of_four_distinct_kinds()
    {
        var principal = ActorIdentity.ForPrincipal(PrincipalId.Create("a"));
        var agent = ActorIdentity.ForAgent(AgentId.Create("a"));
        var service = ActorIdentity.ForService(ServiceId.Create("a"));
        var external = ActorIdentity.ForExternalSystem(ExternalSystemId.Create("a"));

        ActorIdentity[] all = [principal, agent, service, external];
        Assert.Equal(4, all.Distinct().Count());
        Assert.Equal([ActorKind.Principal, ActorKind.Agent, ActorKind.Service, ActorKind.ExternalSystem], all.Select(a => a.Kind).ToArray());

        foreach (var actor in all)
        {
            var present = new object?[] { actor.Principal, actor.Agent, actor.Service, actor.ExternalSystem }.Count(member => member is not null);
            Assert.Equal(1, present);
        }

        Assert.Equal(ActorIdentity.ForAgent(AgentId.Create("a")), agent);
        Assert.Throws<ArgumentNullException>(() => ActorIdentity.ForPrincipal(null!));
        Assert.Throws<ArgumentNullException>(() => ActorIdentity.ForAgent(null!));
        Assert.Throws<ArgumentNullException>(() => ActorIdentity.ForService(null!));
        Assert.Throws<ArgumentNullException>(() => ActorIdentity.ForExternalSystem(null!));
    }

    [Fact]
    public void The_initiating_principal_is_a_principal_and_is_separate_from_the_actor()
    {
        var envelope = Valid() with
        {
            Actor = ActorIdentity.ForAgent(AgentId.Create("agent-1")),
            InitiatingPrincipal = PrincipalId.Create("owner"),
        };

        Assert.Equal(ActorKind.Agent, envelope.Actor!.Kind);
        Assert.Equal(PrincipalId.Create("owner"), envelope.InitiatingPrincipal);
        AssertAccepted(ContractValidator.Validate(envelope, [Definition(initiatingPrincipal: true)]));
    }

    [Fact]
    public void A_payload_is_either_opaque_inline_content_or_a_reference_and_core_does_not_interpret_it()
    {
        byte[] buffer = [1, 2, 3];
        var inline = EnvelopePayload.Inline(buffer);
        var reference = EnvelopePayload.ReferenceTo(PayloadReference.Create("domain-content-1"));

        Assert.True(inline.IsInline);
        Assert.False(inline.IsReference);
        Assert.True(reference.IsReference);
        Assert.False(reference.IsInline);
        Assert.Equal<byte>([1, 2, 3], inline.InlineContent.ToArray());
        Assert.True(reference.InlineContent.IsEmpty);

        // The caller's buffer is copied: later changes cannot alter the payload.
        buffer[0] = 99;
        Assert.Equal<byte>([1, 2, 3], inline.InlineContent.ToArray());

        Assert.Equal(EnvelopePayload.Inline([1, 2, 3]), inline);
        Assert.NotEqual(EnvelopePayload.Inline([1, 2, 4]), inline);
        Assert.NotEqual(inline, reference);
        Assert.Equal(EnvelopePayload.ReferenceTo(PayloadReference.Create("domain-content-1")), reference);
        Assert.Throws<ArgumentNullException>(() => EnvelopePayload.ReferenceTo(null!));

        Assert.All(new[] { inline, reference, EnvelopePayload.Inline([]) }, payload =>
            AssertAccepted(ContractValidator.Validate(Valid() with { Payload = payload }, [Definition()])));
    }

    // ---- shape, determinism, immutability -------------------------------------------------------

    [Fact]
    public void The_envelope_carries_exactly_the_frozen_fields_and_no_extension_bag()
    {
        string[] frozen =
        [
            "ContractType", "ContractVersion", "Id", "Timestamp", "Actor", "InitiatingPrincipal",
            "Task", "Operation", "Correlation", "Causation", "Environment", "Payload",
        ];

        var members = typeof(ContractEnvelope).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name);
        Assert.Equal(frozen.Order(StringComparer.Ordinal), members.Order(StringComparer.Ordinal));

        // No free text, no untyped object, no map: unknown fields cannot carry inferred semantics.
        Assert.All(typeof(ContractEnvelope).GetProperties(), property =>
        {
            Assert.NotEqual(typeof(string), property.PropertyType);
            Assert.NotEqual(typeof(object), property.PropertyType);
            Assert.False(property.PropertyType.IsGenericType && property.PropertyType.GetGenericTypeDefinition() == typeof(Dictionary<,>));
        });
    }

    [Fact]
    public void Validation_is_deterministic_and_does_not_change_its_inputs()
    {
        var envelope = Valid() with { ContractVersion = V2 };
        var before = envelope with { };
        ContractDefinition[] supported = [Definition(V1)];

        var first = ContractValidator.Validate(envelope, supported);
        var second = ContractValidator.Validate(envelope, supported);

        Assert.Equal(first, second);
        Assert.Equal(before, envelope);
        Assert.Single(supported);

        var ok1 = ContractValidator.Validate(Valid(), [Definition()]);
        var ok2 = ContractValidator.Validate(Valid(), [Definition()]);
        Assert.Equal(ok1, ok2);
    }

    [Fact]
    public void Only_core_can_construct_envelope_decisions_and_they_cannot_be_edited()
    {
        Assert.Empty(typeof(EnvelopeAccepted).GetConstructors());
        Assert.Empty(typeof(EnvelopeRejected).GetConstructors());
        Assert.All(typeof(EnvelopeAccepted).GetProperties(), property => Assert.Null(property.SetMethod));
        Assert.All(typeof(EnvelopeRejected).GetProperties(), property => Assert.Null(property.SetMethod));
    }

    [Fact]
    public void Null_arguments_are_caller_errors()
    {
        Assert.Throws<ArgumentNullException>(() => ContractValidator.Validate(null!, [Definition()]));
        Assert.Throws<ArgumentNullException>(() => ContractValidator.Validate(Valid(), null!));
    }

    [Fact]
    public void The_contract_model_assumes_no_transport_or_serialization()
    {
        var assembly = typeof(ContractEnvelope).Assembly;
        var types = assembly.GetExportedTypes().Where(type => type.Namespace == "Jarvis.Core.Contracts").ToList();
        Assert.NotEmpty(types);

        var attributeNamespaces = types
            .SelectMany(type => type.GetCustomAttributes(false).Concat(type.GetProperties().SelectMany(p => p.GetCustomAttributes(false))))
            .Select(attribute => attribute.GetType().Namespace ?? string.Empty);

        Assert.DoesNotContain(attributeNamespaces, ns => ns.StartsWith("System.Text.Json", StringComparison.Ordinal)
                                                         || ns.StartsWith("System.Runtime.Serialization", StringComparison.Ordinal)
                                                         || ns.StartsWith("System.Xml", StringComparison.Ordinal));
        Assert.DoesNotContain(types, type => type.IsDefined(typeof(SerializableAttribute), false));
        Assert.DoesNotContain(
            assembly.GetReferencedAssemblies().Select(name => name.Name ?? string.Empty),
            name => name.Contains("Json", StringComparison.OrdinalIgnoreCase) || name.StartsWith("System.Net", StringComparison.Ordinal));
    }
}