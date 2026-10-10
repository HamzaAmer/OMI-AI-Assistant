using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Application.TaskControl;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.Tests;

public partial class TaskControlServiceTests
{
    [Fact]
    public async Task Applied_control_publishes_the_facts_in_order_with_distinct_message_ids()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause);
        var applied = Assert.IsType<TaskControlResult.Applied>(r);
        var published = Assert.IsType<EventPublicationResult.Published>(applied.Publication);
        Assert.Equal(applied.Facts.Length, rig.Published.Count);
        Assert.Equal(applied.Facts.Select(CoreFactEnvelopeMapper.ContractTypeOf), rig.Published.Select(e => e.ContractType!));
        Assert.Equal(published.Prepared.Envelopes, rig.Published);
        Assert.Equal(rig.Published.Count, rig.Published.Select(e => e.Id).Distinct().Count());
        Assert.All(rig.Published, e => Assert.True(ContractValidator.Validate(e, CoreFactEnvelopeMapper.Definitions).IsAccepted));
    }

    [Fact]
    public async Task Publication_happens_only_after_save_and_audit_handling()
    {
        var (_, rig) = await Run(TaskState.Ready, ControlCommand.Pause);
        var publish = rig.Log.IndexOf("publish");
        Assert.True(rig.Log.IndexOf("save") < rig.Log.LastIndexOf("completion"));
        Assert.True(rig.Log.LastIndexOf("completion") < publish);
        Assert.True(rig.Log.IndexOf("policy") < rig.Log.IndexOf("save"));
        Assert.True(rig.Log.IndexOf("intent") < rig.Log.IndexOf("policy"));
    }

    [Fact]
    public async Task Repository_conflict_publishes_nothing()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.Conflict = true);
        Assert.IsType<TaskControlResult.RepositoryConflict>(r);
        Assert.Null(r.Publication);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task Core_rejection_publishes_nothing()
    {
        var (r, rig) = await Run(TaskState.Paused, ControlCommand.Pause);
        Assert.IsType<TaskControlResult.CoreRejected>(r);
        Assert.Null(r.Publication);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("unavailable")]
    [InlineData("intent")]
    [InlineData("boundary")]
    public async Task Other_non_committing_outcomes_publish_nothing(string kind)
    {
        var state = kind == "boundary" ? TaskState.Running : TaskState.Ready;
        var (r, rig) = await Run(state, ControlCommand.Pause, x =>
        {
            if (kind == "deny") x.Decision = new PolicyDecision.Deny();
            if (kind == "unavailable") x.Decision = new PolicyDecision.Unavailable();
            if (kind == "intent") x.IntentResult = new AuditIntentResult.Unavailable();
            if (kind == "boundary") x.BoundaryResult = new SafePauseBoundaryResult.NotReached();
        });
        Assert.Null(r.Publication);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task Publication_failure_is_explicit_and_does_not_roll_back_the_task()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.FailPublishAt = 0);
        var applied = Assert.IsType<TaskControlResult.Applied>(r);
        Assert.Same(TaskState.Paused, applied.Task.State);
        var failed = Assert.IsType<EventPublicationResult.Failed>(applied.Publication);
        Assert.Equal(0, failed.PublishedCount);
        Assert.Equal(applied.Facts.Length, failed.Unpublished.Envelopes.Length);
        Assert.Single(rig.Saves);
        Assert.Empty(rig.Published);
        Assert.Equal(TaskControlAuditStatus.Closed, r.Audit);
    }

    [Fact]
    public async Task Audit_and_publication_outcomes_are_independent()
    {
        var (a, _) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.CompletionResult = new AuditRecordResult.Unavailable());
        var gap = Assert.IsType<TaskControlResult.AppliedWithAuditGap>(a);
        Assert.Equal(TaskControlAuditStatus.GapRecorded, a.Audit);
        Assert.IsType<EventPublicationResult.Published>(gap.Publication);
        Assert.IsType<EventPublicationResult.Published>(gap.Change.Publication);

        var (b, _) = await Run(TaskState.Ready, ControlCommand.Pause, x =>
        {
            x.CompletionResult = new AuditRecordResult.Unavailable();
            x.GapResult = new AuditRecordResult.Unavailable();
            x.FailPublishAt = 0;
        });
        Assert.IsType<TaskControlResult.AppliedWithUnrecordedAuditGap>(b);
        Assert.Equal(TaskControlAuditStatus.GapUnrecorded, b.Audit);
        Assert.IsType<EventPublicationResult.Failed>(b.Publication);
    }

    [Fact]
    public async Task Request_correlation_and_causation_reach_the_envelopes_separately()
    {
        var corr = CorrelationId.Create("request-corr");
        var caus = CausationId.Create("request-caus");
        var rig = new Rig().With(In(TaskState.Ready));
        await rig.Service().ExecuteAsync(Req(ControlCommand.Pause) with { Correlation = corr, Causation = caus });
        Assert.All(rig.Published, e =>
        {
            Assert.Equal(corr, e.Correlation);
            Assert.Equal(caus, e.Causation);
            Assert.Equal(Actor, e.Actor);
            Assert.Equal(Principal, e.InitiatingPrincipal);
            Assert.Equal(Id, e.Task);
        });
    }

    [Fact]
    public async Task Missing_correlation_is_established_by_the_service_and_absent_causation_stays_absent()
    {
        var (_, rig) = await Run(TaskState.Ready, ControlCommand.Pause);
        Assert.All(rig.Published, e =>
        {
            Assert.StartsWith("corr-", e.Correlation!.Value);
            Assert.Null(e.Causation);
        });
        Assert.Single(rig.Published.Select(e => e.Correlation).Distinct());
    }

    [Fact]
    public async Task Envelope_time_is_the_fact_time_from_the_clock()
    {
        var (_, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.Now = new Jarvis.Core.Timestamp(555));
        Assert.All(rig.Published, e => Assert.Equal(new Jarvis.Core.Timestamp(555), e.Timestamp));
    }

    [Fact]
    public async Task Every_published_payload_comes_from_the_materializer_in_fact_order()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause);
        var applied = Assert.IsType<TaskControlResult.Applied>(r);
        Assert.Equal(applied.Facts.Length, rig.Materialized.Count);
        Assert.Equal(applied.Facts, rig.Materialized.Select(m => m.Fact));
        for (var i = 0; i < rig.Published.Count; i++)
            Assert.Same(rig.Materialized[i].Payload, rig.Published[i].Payload);
        Assert.DoesNotContain(rig.Published, e => e.Payload!.Reference!.Value == e.Id!.Value);
    }

    [Fact]
    public async Task Materialization_happens_after_save_and_audit_and_before_publication()
    {
        var (_, rig) = await Run(TaskState.Ready, ControlCommand.Pause);
        Assert.True(rig.Log.IndexOf("save") < rig.Log.IndexOf("materialize"));
        Assert.True(rig.Log.LastIndexOf("completion") < rig.Log.IndexOf("materialize"));
        Assert.True(rig.Log.LastIndexOf("materialize") < rig.Log.IndexOf("publish"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Materialization_failure_publishes_zero_events_and_keeps_the_task(int failAt)
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.FailMaterializeAt = failAt);
        var applied = Assert.IsType<TaskControlResult.Applied>(r);
        Assert.Same(TaskState.Paused, applied.Task.State);
        Assert.Equal(failAt, Assert.IsType<EventPublicationResult.MaterializationFailed>(applied.Publication).FactIndex);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Empty(rig.Published);
        Assert.Single(rig.Saves);
        Assert.Equal(TaskControlAuditStatus.Closed, r.Audit);
    }

    [Fact]
    public async Task Nothing_is_materialized_when_nothing_was_saved()
    {
        var (_, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.Conflict = true);
        Assert.Empty(rig.Materialized);
        Assert.DoesNotContain("materialize", rig.Log);
    }

    [Fact]
    public async Task Actor_and_initiating_principal_remain_distinct_in_published_envelopes()
    {
        var agent = ActorIdentity.ForAgent(AgentId.Create("agent-7"));
        var rig = new Rig().With(In(TaskState.Ready));
        await rig.Service().ExecuteAsync(new TaskControlRequest(Id, ControlCommand.Pause, agent, Principal));
        Assert.NotEmpty(rig.Published);
        Assert.All(rig.Published, e =>
        {
            Assert.Equal(agent, e.Actor);
            Assert.Null(e.Actor!.Principal);
            Assert.Equal(Principal, e.InitiatingPrincipal);
        });
    }

    [Fact]
    public async Task Environment_comes_from_application_context_and_is_set_on_every_envelope()
    {
        var (_, rig) = await Run(TaskState.Ready, ControlCommand.Pause);
        Assert.All(rig.Published, e => Assert.Equal(EnvironmentReference.Create("env-1"), e.Environment));
    }
}
