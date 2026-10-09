using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

/// <summary>Boundaries between the contract model, the Task lifecycle and the failure model.</summary>
public sealed class ContractBoundaryTests
{
    private static readonly ContractType Type = ContractType.Create("task.event");

    private static IEnumerable<string?> NamespacesReferencedBy(string ns) =>
        typeof(ContractEnvelope).Assembly.GetExportedTypes()
            .Where(type => type.Namespace == ns)
            .SelectMany(Fixtures.MemberTypes)
            .Select(type => type.Namespace)
            .Distinct();

    [Fact]
    public void The_contract_model_does_not_depend_on_the_lifecycle_or_the_failure_model()
    {
        var referenced = NamespacesReferencedBy("Jarvis.Core.Contracts").ToList();

        Assert.DoesNotContain("Jarvis.Core.Lifecycle", referenced);
        Assert.DoesNotContain("Jarvis.Core.Failure", referenced);
    }

    [Fact]
    public void The_lifecycle_does_not_depend_on_the_contract_model_or_the_failure_model()
    {
        var referenced = NamespacesReferencedBy("Jarvis.Core.Lifecycle").ToList();

        Assert.DoesNotContain("Jarvis.Core.Contracts", referenced);
        Assert.DoesNotContain("Jarvis.Core.Failure", referenced);
    }

    [Fact]
    public void The_contract_and_failure_models_do_not_depend_on_each_other()
    {
        Assert.DoesNotContain("Jarvis.Core.Failure", NamespacesReferencedBy("Jarvis.Core.Contracts"));
        Assert.DoesNotContain("Jarvis.Core.Contracts", NamespacesReferencedBy("Jarvis.Core.Failure"));
    }

    [Fact]
    public void Time_is_one_neutral_primitive_shared_by_the_lifecycle_and_the_contracts()
    {
        Assert.Equal("Jarvis.Core", typeof(Timestamp).Namespace);
        Assert.Equal(typeof(Timestamp?), typeof(TransitionContext).GetProperty("Timestamp")!.PropertyType);
        Assert.Equal(typeof(Timestamp?), typeof(ContractEnvelope).GetProperty("Timestamp")!.PropertyType);
    }

    [Fact]
    public void The_lifecycle_violation_categories_stay_lifecycle_specific()
    {
        Assert.Equal(
            [
                "NonCanonicalTransition", "TerminalSource", "MissingOrMalformedContext", "ExecutorAttemptRuleViolation",
                "ReconciliationRestriction", "MissingControlEvidence", "InconsistentInputState",
            ],
            Enum.GetNames<ViolationCategory>());
        Assert.DoesNotContain(Enum.GetNames<ViolationCategory>(), name => name.Contains("Contract", StringComparison.Ordinal));
    }

    [Fact]
    public void Contract_validation_has_its_own_violation_vocabulary()
    {
        Assert.Equal(
            ["MissingRequiredField", "UnsupportedContractType", "UnsupportedContractVersion"],
            Enum.GetNames<ContractViolationCategory>());

        var envelope = new ContractEnvelope(null, null, null, null, null, null, null, null, null, null, null, null);
        var rejected = Assert.IsType<EnvelopeRejected>(ContractValidator.Validate(envelope, []));
        Assert.All(rejected.Violations, violation => Assert.IsType<ContractViolation>(violation));
    }

    // ---- message identity versus event identity -----------------------------------------------

    [Fact]
    public void A_message_identity_cannot_be_confused_with_an_event_identity()
    {
        Assert.NotEqual(typeof(MessageId), typeof(EventId));
        Assert.False(MessageId.Create("same").Equals(EventId.Create("same")));
        Assert.False(EventId.Create("same").Equals(MessageId.Create("same")));

        // The envelope identifies itself with a MessageId; an EventId is never an envelope member.
        Assert.Equal(typeof(MessageId), typeof(ContractEnvelope).GetProperty("Id")!.PropertyType);
        Assert.DoesNotContain(typeof(ContractEnvelope).GetProperties(), property => property.PropertyType == typeof(EventId));
    }

    [Fact]
    public void An_event_identity_is_carried_as_causation_only_through_the_causation_type()
    {
        // The identity of an Event and the causation it creates are separate values of separate kinds.
        var eventId = EventId.Create("event-b");
        var causation = CausationId.Create(eventId.Value);

        Assert.NotEqual<object>(eventId, causation);
        Assert.Equal(eventId.Value, causation.Value);
    }

    // ---- deterministic rejection of unsupported versions ---------------------------------------

    private static ContractEnvelope Envelope(ContractVersion version) => new(
        Type,
        version,
        MessageId.Create("message-1"),
        new Timestamp(1),
        ActorIdentity.ForService(ServiceId.Create("svc")),
        null, null, null,
        CorrelationId.Create("c-1"),
        null,
        EnvironmentReference.Create("DEMO"),
        EnvelopePayload.ReferenceTo(PayloadReference.Create("p-1")));

    [Fact]
    public void An_unsupported_version_is_rejected_the_same_way_every_time_and_in_any_definition_order()
    {
        var v1 = new ContractDefinition(Type, ContractVersion.Create("v1"));
        var v2 = new ContractDefinition(Type, ContractVersion.Create("v2"));
        var other = new ContractDefinition(ContractType.Create("other"), ContractVersion.Create("v9"));
        var envelope = Envelope(ContractVersion.Create("v3"));

        ContractDefinition[][] orders =
            [[v1, v2, other], [v2, v1, other], [other, v2, v1], [other, v1, v2], [v1, other, v2], [v2, other, v1]];

        var first = ContractValidator.Validate(envelope, orders[0]);
        var rejected = Assert.IsType<EnvelopeRejected>(first);
        Assert.Equal(ContractViolationCategory.UnsupportedContractVersion, rejected.PrimaryCategory);
        Assert.Equal(["contract.version.unsupported"], rejected.Violations.Select(v => v.Rule).ToArray());

        foreach (var order in orders)
        {
            for (var repeat = 0; repeat < 25; repeat++)
            {
                Assert.Equal(first, ContractValidator.Validate(envelope, order));
            }
        }
    }

    [Fact]
    public void A_supported_version_is_accepted_in_any_definition_order()
    {
        var v1 = new ContractDefinition(Type, ContractVersion.Create("v1"));
        var v2 = new ContractDefinition(Type, ContractVersion.Create("v2"));

        foreach (var order in new[] { new[] { v1, v2 }, new[] { v2, v1 } })
        {
            var accepted = Assert.IsType<EnvelopeAccepted>(ContractValidator.Validate(Envelope(ContractVersion.Create("v2")), order));
            Assert.Equal(v2, accepted.Definition);
        }
    }
}