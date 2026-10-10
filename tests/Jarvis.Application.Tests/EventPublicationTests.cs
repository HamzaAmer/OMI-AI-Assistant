using System.Reflection;
using System.Text.RegularExpressions;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Application.Tests;

public class EventPublicationTests
{
    private static readonly TaskId Task1 = TaskId.Create("task-1");
    private static readonly OperationId Op1 = OperationId.Create("op-1");
    private static readonly CorrelationId Corr = CorrelationId.Create("corr-1");
    private static readonly CausationId Caus = CausationId.Create("caus-1");
    private static readonly PrincipalId Principal = PrincipalId.Create("p1");
    private static readonly AgentId Agent = AgentId.Create("agent-1");

    private static readonly FactPublicationContext Context = new(
        ActorIdentity.ForAgent(Agent), Principal, Corr, Caus, EnvironmentReference.Create("env-1"));

    private static object Sample(Type t) =>
        t == typeof(TaskId) ? Task1
        : t == typeof(Timestamp) ? new Timestamp(77)
        : t == typeof(TaskState) ? TaskState.Ready
        : t == typeof(ExecutionAttemptId) ? ExecutionAttemptId.Create("ea-1")
        : t == typeof(ExecutorReference) ? ExecutorReference.Create("exec-1")
        : t == typeof(AttemptTerminationReason) ? AttemptTerminationReason.Completed
        : t == typeof(EvidenceReference) ? EvidenceReference.Create("ev-1")
        : t == typeof(ControlCommand) ? ControlCommand.Pause
        : t == typeof(OperationId) ? Op1
        : t == typeof(OperationAttemptId) ? OperationAttemptId.Create("oa-1")
        : t == typeof(ReconciliationDisposition) ? ReconciliationDisposition.SafeFurtherExecution
        : throw new NotSupportedException(t.Name);

    // Core facts have internal constructors, so each is built by reflection exactly as Core would, with nullable members left empty.
    private static CoreFact Make(Type factType)
    {
        var ctor = factType.GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(c => !(c.GetParameters().Length == 1 && c.GetParameters()[0].ParameterType == factType));
        var args = ctor.GetParameters().Select(p =>
            Nullable.GetUnderlyingType(p.ParameterType) is null && p.ParameterType.IsClass && IsNullable(p) ? null : Sample(p.ParameterType)).ToArray();
        return (CoreFact)ctor.Invoke(args);
    }

    private static bool IsNullable(ParameterInfo p) =>
        new NullabilityInfoContext().Create(p).WriteState == NullabilityState.Nullable;

    private static IEnumerable<Type> AllCoreFactTypes() =>
        typeof(CoreFact).Assembly.GetExportedTypes().Where(t => t.IsSubclassOf(typeof(CoreFact)) && !t.IsAbstract);

    public static IEnumerable<object[]> FactTypes() => AllCoreFactTypes().Select(t => new object[] { t });

    private static EnvelopePayload PayloadFor(string tag) => EnvelopePayload.ReferenceTo(PayloadReference.Create(tag));

    private sealed class Ids : IIdentityGenerator
    {
        public int N;
        public TaskId NewTaskId() => TaskId.Create($"t{++N}");
        public ExecutionAttemptId NewExecutionAttemptId() => ExecutionAttemptId.Create($"e{++N}");
        public OperationId NewOperationId() => OperationId.Create($"o{++N}");
        public OperationAttemptId NewOperationAttemptId() => OperationAttemptId.Create($"a{++N}");
        public MessageId NewMessageId() => MessageId.Create($"m{++N}");
        public EventId NewEventId() => EventId.Create($"v{++N}");
        public CorrelationId NewCorrelationId() => CorrelationId.Create($"c{++N}");
        public CausationId NewCausationId() => CausationId.Create($"k{++N}");
    }

    private sealed class Payloads : IEventPayloadMaterializer
    {
        public readonly List<CoreFact> Asked = [];
        public readonly Dictionary<CoreFact, EnvelopePayload> Given = new(ReferenceEqualityComparer.Instance);
        public int? FailAt;
        public bool Throw;

        public Task<EventPayloadResult> MaterializeAsync(CoreFact fact, CancellationToken cancellationToken = default)
        {
            var call = Asked.Count;
            Asked.Add(fact);
            if (FailAt == call)
            {
                return Throw ? throw new IOException("store down") : Task.FromResult<EventPayloadResult>(new EventPayloadResult.Failed());
            }

            var payload = PayloadFor($"payload-{call}");
            Given[fact] = payload;
            return Task.FromResult<EventPayloadResult>(new EventPayloadResult.Materialized(payload));
        }
    }

    private sealed class Publisher : IEventPublisher
    {
        public readonly List<ContractEnvelope> Accepted = [];
        public int Calls;
        public int? FailAt;

        public Task PublishAsync(ContractEnvelope envelope, CancellationToken cancellationToken = default)
        {
            var call = Calls++;
            if (FailAt == call) throw new IOException("down");
            Accepted.Add(envelope);
            return Task.CompletedTask;
        }
    }

    private static EventPublicationCoordinator Coordinator(Ids ids, Payloads payloads, Publisher pub) => new(ids, payloads, pub);

    [Fact]
    public void Every_Core_fact_type_has_a_mapping()
    {
        Assert.Equal(AllCoreFactTypes().Select(t => t.Name).Order(), CoreFactEnvelopeMapper.SupportedFacts.Select(t => t.Name).Order());
        Assert.Equal(11, CoreFactEnvelopeMapper.SupportedFacts.Count);
    }

    [Fact]
    public void Catalog_has_an_explicit_v1_entry_for_each_of_the_11_Core_facts()
    {
        var defs = CoreFactEnvelopeMapper.Definitions;
        Assert.Equal(11, defs.Count);
        Assert.Equal(11, defs.Select(d => d.Type).Distinct().Count());
        Assert.All(defs, d =>
        {
            Assert.Equal("1", d.Version.Value);
            Assert.Matches(new Regex(@"^core\.(task|operation)\.[a-z]+(-[a-z]+)*$"), d.Type.Value);
            Assert.True(d.RequiresTask);
        });
        Assert.Equal(
            ["core.operation.attempt-concluded", "core.operation.attempt-started", "core.operation.outcome-reconciliation-recorded",
             "core.operation.registered", "core.operation.unknown-outcome-recorded", "core.task.control-action-accepted",
             "core.task.created", "core.task.execution-attempt-ended", "core.task.execution-attempt-started",
             "core.task.executor-handoff-recorded", "core.task.state-changed"],
            defs.Select(d => d.Type.Value).Order().ToArray());
        Assert.Equal(5, defs.Count(d => d.RequiresOperation));
    }

    [Theory]
    [MemberData(nameof(FactTypes))]
    public void Every_supported_fact_maps_to_a_valid_envelope(Type factType)
    {
        var envelope = CoreFactEnvelopeMapper.Map(Make(factType), MessageId.Create("m-1"), Context, PayloadFor("p"));
        var decision = ContractValidator.Validate(envelope, CoreFactEnvelopeMapper.Definitions);
        Assert.True(decision.IsAccepted, string.Join(",", (decision as EnvelopeRejected)?.Violations ?? []));
    }

    [Theory]
    [MemberData(nameof(FactTypes))]
    public void Envelope_carries_fact_time_task_message_payload_and_context(Type factType)
    {
        var fact = Make(factType);
        var payload = PayloadFor("supplied");
        var e = CoreFactEnvelopeMapper.Map(fact, MessageId.Create("m-9"), Context, payload);
        Assert.Equal(fact.OccurredAt, e.Timestamp);
        Assert.Equal(fact.TaskId, e.Task);
        Assert.Equal(MessageId.Create("m-9"), e.Id);
        Assert.Equal(Corr, e.Correlation);
        Assert.Equal(Caus, e.Causation);
        Assert.Equal(Context.Environment, e.Environment);
        Assert.Equal(CoreFactEnvelopeMapper.Version, e.ContractVersion);
        Assert.Same(payload, e.Payload);
    }

    [Theory]
    [MemberData(nameof(FactTypes))]
    public void Actor_and_initiating_principal_stay_distinct(Type factType)
    {
        var e = CoreFactEnvelopeMapper.Map(Make(factType), MessageId.Create("m"), Context, PayloadFor("p"));
        Assert.Equal(ActorKind.Agent, e.Actor!.Kind);
        Assert.Equal(Agent, e.Actor.Agent);
        Assert.Null(e.Actor.Principal);
        Assert.Equal(Principal, e.InitiatingPrincipal);
    }

    [Theory]
    [MemberData(nameof(FactTypes))]
    public void Operation_reference_is_preserved_exactly_for_operation_facts(Type factType)
    {
        var e = CoreFactEnvelopeMapper.Map(Make(factType), MessageId.Create("m"), Context, PayloadFor("p"));
        Assert.Equal(factType.Namespace == "Jarvis.Core.Operations" ? Op1 : null, e.Operation);
    }

    [Fact]
    public void Contract_type_is_deterministic_per_fact_type_and_distinct_across_types()
    {
        var types = AllCoreFactTypes().Select(t => CoreFactEnvelopeMapper.ContractTypeOf(Make(t))).ToList();
        Assert.Equal(types.Count, types.Distinct().Count());
        Assert.Equal(types, AllCoreFactTypes().Select(t => CoreFactEnvelopeMapper.ContractTypeOf(Make(t))).ToList());
    }

    [Fact]
    public void Correlation_and_causation_stay_separate_and_causation_may_be_absent()
    {
        var fact = Make(typeof(TaskCreated));
        var without = CoreFactEnvelopeMapper.Map(fact, MessageId.Create("m"), Context with { Causation = null }, PayloadFor("p"));
        Assert.Null(without.Causation);
        Assert.Equal(Corr, without.Correlation);
        var with = CoreFactEnvelopeMapper.Map(fact, MessageId.Create("m"), Context, PayloadFor("p"));
        Assert.Equal(Caus, with.Causation);
        Assert.Equal(Corr, with.Correlation);
    }

    [Fact]
    public void Mapper_fabricates_no_payload_and_has_no_clock_identity_or_transport_dependency()
    {
        var mapper = typeof(CoreFactEnvelopeMapper);
        Assert.True(mapper.IsAbstract && mapper.IsSealed);
        Assert.DoesNotContain(mapper.GetMethods().SelectMany(m => m.GetParameters()), p => p.ParameterType == typeof(IClock) || p.ParameterType == typeof(IIdentityGenerator) || p.ParameterType == typeof(IEventPublisher));
        Assert.Contains(typeof(CoreFactEnvelopeMapper).GetMethod("Map")!.GetParameters(), p => p.ParameterType == typeof(EnvelopePayload));
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Jarvis.Application", "Events", "CoreFactEnvelopeMapper.cs"));
        Assert.DoesNotContain("PayloadReference", text);
        Assert.DoesNotContain("EnvelopePayload.", text);
        foreach (var word in new[] { "Json", "Protobuf", "Encoding", "Kafka" })
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Every_envelope_payload_comes_from_the_materializer_and_in_order()
    {
        var payloads = new Payloads();
        var facts = new[] { Make(typeof(TaskStateChanged)), Make(typeof(ControlActionAccepted)), Make(typeof(ExecutionAttemptEnded)) };
        var ready = Assert.IsType<PublicationPreparation.Ready>(await Coordinator(new Ids(), payloads, new Publisher()).PrepareAsync(facts, Context));
        Assert.Equal(facts, payloads.Asked);
        for (var i = 0; i < facts.Length; i++)
            Assert.Same(payloads.Given[facts[i]], ready.Prepared.Envelopes[i].Payload);
    }

    [Fact]
    public async Task Prepare_gives_each_fact_its_own_identity_and_keeps_order()
    {
        var facts = new[] { Make(typeof(TaskStateChanged)), Make(typeof(ControlActionAccepted)), Make(typeof(ExecutionAttemptEnded)) };
        var ready = Assert.IsType<PublicationPreparation.Ready>(await Coordinator(new Ids(), new Payloads(), new Publisher()).PrepareAsync(facts, Context));
        Assert.Equal(3, ready.Prepared.Envelopes.Select(e => e.Id).Distinct().Count());
        Assert.Equal(facts.Select(CoreFactEnvelopeMapper.ContractTypeOf), ready.Prepared.Envelopes.Select(e => e.ContractType!));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public async Task Materialization_failure_withholds_the_whole_batch(int failAt, bool throws)
    {
        var payloads = new Payloads { FailAt = failAt, Throw = throws };
        var pub = new Publisher();
        var ids = new Ids();
        var facts = new[] { Make(typeof(TaskStateChanged)), Make(typeof(ControlActionAccepted)), Make(typeof(ExecutionAttemptEnded)) };
        var result = await Coordinator(ids, payloads, pub).PublishFactsAsync(facts, Context);
        Assert.Equal(failAt, Assert.IsType<EventPublicationResult.MaterializationFailed>(result).FactIndex);
        Assert.Equal(0, pub.Calls);
        Assert.Empty(pub.Accepted);
        Assert.Equal(0, ids.N);
    }

    [Fact]
    public async Task Publish_sends_envelopes_in_order_and_reports_published()
    {
        var pub = new Publisher();
        var c = Coordinator(new Ids(), new Payloads(), pub);
        var result = await c.PublishFactsAsync([Make(typeof(TaskStateChanged)), Make(typeof(ControlActionAccepted))], Context);
        var published = Assert.IsType<EventPublicationResult.Published>(result);
        Assert.Equal(published.Prepared.Envelopes.ToArray(), pub.Accepted);
    }

    [Fact]
    public async Task Failure_stops_in_order_returns_unpublished_tail_and_keeps_message_ids_on_retry()
    {
        var pub = new Publisher { FailAt = 1 };
        var ids = new Ids();
        var c = Coordinator(ids, new Payloads(), pub);
        var ready = Assert.IsType<PublicationPreparation.Ready>(await c.PrepareAsync(
            [Make(typeof(TaskStateChanged)), Make(typeof(ControlActionAccepted)), Make(typeof(ExecutionAttemptEnded))], Context));
        var prepared = ready.Prepared;
        var idsUsed = ids.N;

        var failed = Assert.IsType<EventPublicationResult.Failed>(await c.PublishAsync(prepared));
        Assert.Equal(1, failed.PublishedCount);
        Assert.Equal(prepared.Envelopes[1..].ToArray(), failed.Unpublished.Envelopes.ToArray());
        Assert.Equal(2, pub.Calls);

        pub.FailAt = null;
        Assert.IsType<EventPublicationResult.Published>(await c.PublishAsync(failed.Unpublished));
        Assert.Equal(idsUsed, ids.N);
        Assert.Equal(prepared.Envelopes.Select(e => e.Id), pub.Accepted.Select(e => e.Id));
    }

    [Fact]
    public async Task Retrying_the_same_prepared_batch_keeps_every_message_id()
    {
        var pub = new Publisher();
        var ids = new Ids();
        var c = Coordinator(ids, new Payloads(), pub);
        var ready = Assert.IsType<PublicationPreparation.Ready>(await c.PrepareAsync([Make(typeof(TaskCreated)), Make(typeof(TaskStateChanged))], Context));
        await c.PublishAsync(ready.Prepared);
        await c.PublishAsync(ready.Prepared);
        Assert.Equal(4, pub.Accepted.Count);
        Assert.Equal(pub.Accepted.Take(2).Select(e => e.Id), pub.Accepted.Skip(2).Select(e => e.Id));
        Assert.Equal(2, ids.N);
    }

    [Fact]
    public async Task Failure_result_does_not_claim_publication()
    {
        var pub = new Publisher { FailAt = 0 };
        var result = await Coordinator(new Ids(), new Payloads(), pub).PublishFactsAsync([Make(typeof(TaskCreated))], Context);
        var failed = Assert.IsType<EventPublicationResult.Failed>(result);
        Assert.Equal(0, failed.PublishedCount);
        Assert.Empty(pub.Accepted);
    }

    [Fact]
    public async Task Cancellation_is_not_swallowed()
    {
        var c = new EventPublicationCoordinator(new Ids(), new Payloads(), new CancelingPublisher());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.PublishAsync(
            new PreparedPublication([CoreFactEnvelopeMapper.Map(Make(typeof(TaskCreated)), MessageId.Create("m"), Context, PayloadFor("p"))]),
            cts.Token));
    }

    private sealed class CancelingPublisher : IEventPublisher
    {
        public Task PublishAsync(ContractEnvelope envelope, CancellationToken cancellationToken = default) =>
            Task.FromCanceled(cancellationToken);
    }

    [Fact]
    public async Task Empty_fact_list_publishes_nothing()
    {
        var pub = new Publisher();
        Assert.IsType<EventPublicationResult.Published>(await Coordinator(new Ids(), new Payloads(), pub).PublishFactsAsync([], Context));
        Assert.Equal(0, pub.Calls);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Jarvis.sln"))) d = d.Parent;
        return d!.FullName;
    }
}
