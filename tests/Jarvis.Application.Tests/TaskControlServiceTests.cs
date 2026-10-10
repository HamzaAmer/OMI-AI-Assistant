using System.Collections.Immutable;
using System.Reflection;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Application.TaskControl;
using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.Tests;

public partial class TaskControlServiceTests
{
    private static readonly TaskId Id = TaskId.Create("task-1");
    private static readonly PrincipalId Principal = PrincipalId.Create("p1");
    private static readonly ActorIdentity Actor = ActorIdentity.ForPrincipal(Principal);
    private static readonly EvidenceReference AuthEvidence = EvidenceReference.Create("auth-1");
    private static readonly EvidenceReference IntentRef = EvidenceReference.Create("intent-1");
    private static readonly EvidenceReference Boundary = EvidenceReference.Create("boundary-from-port");

    private sealed class Token : StateRevisionToken
    {
    }

    private sealed class Rig
    {
        public readonly List<string> Log = [];
        public readonly Token LoadedToken = new();
        public readonly Token SavedToken = new();
        public TaskLoadResult LoadResult = null!;
        public bool Conflict;
        public Timestamp Now = new(42);
        public PolicyDecision Decision = new PolicyDecision.Allow(AuthEvidence);
        public AuditIntentResult IntentResult = new AuditIntentResult.Recorded(IntentRef);
        public AuditRecordResult CompletionResult = new AuditRecordResult.Recorded();
        public AuditRecordResult GapResult = new AuditRecordResult.Recorded();
        public readonly List<(TaskSnapshot Snapshot, StateRevisionToken Expected)> Saves = [];
        public readonly List<AuditIntent> Intents = [];
        public readonly List<AuditCompletionEvidence> Completions = [];
        public readonly List<AuditGapIncident> Gaps = [];
        public readonly List<TaskControlPolicyRequest> PolicyRequests = [];
        public SafePauseBoundaryResult BoundaryResult = new SafePauseBoundaryResult.Reached(Boundary);
        public int BoundaryCalls;
        public int Loads;
        public readonly List<ContractEnvelope> Published = [];
        public int PublishCalls;
        public int? FailPublishAt;
        public int IdCounter;

        public TaskControlService Service()
        {
            var ids = new Ids(this);
            return new(new Repo(this), new Clock(this), new Policy(this), new Audit(this), new BoundaryPort(this), ids,
                new EventPublicationCoordinator(ids, new Materializer(this), new Publisher(this)), EnvironmentReference.Create("env-1"));
        }

        public readonly List<(CoreFact Fact, EnvelopePayload Payload)> Materialized = [];
        public int? FailMaterializeAt;

        private sealed class Materializer(Rig r) : IEventPayloadMaterializer
        {
            public Task<EventPayloadResult> MaterializeAsync(CoreFact fact, CancellationToken cancellationToken = default)
            {
                r.Log.Add("materialize");
                var call = r.Materialized.Count;
                if (r.FailMaterializeAt == call)
                {
                    r.Materialized.Add((fact, null!));
                    return Task.FromResult<EventPayloadResult>(new EventPayloadResult.Failed());
                }

                var payload = EnvelopePayload.ReferenceTo(PayloadReference.Create($"materialized-{call}"));
                r.Materialized.Add((fact, payload));
                return Task.FromResult<EventPayloadResult>(new EventPayloadResult.Materialized(payload));
            }
        }

        private sealed class Publisher(Rig r) : IEventPublisher
        {
            public Task PublishAsync(ContractEnvelope envelope, CancellationToken cancellationToken = default)
            {
                r.Log.Add("publish");
                var call = r.PublishCalls++;
                if (r.FailPublishAt == call)
                {
                    throw new InvalidOperationException("transport down");
                }

                r.Published.Add(envelope);
                return Task.CompletedTask;
            }
        }

        private sealed class Ids(Rig r) : IIdentityGenerator
        {
            private string Next(string kind) => $"{kind}-{++r.IdCounter}";
            public TaskId NewTaskId() => TaskId.Create(Next("task"));
            public ExecutionAttemptId NewExecutionAttemptId() => ExecutionAttemptId.Create(Next("ea"));
            public OperationId NewOperationId() => OperationId.Create(Next("op"));
            public OperationAttemptId NewOperationAttemptId() => OperationAttemptId.Create(Next("oa"));
            public MessageId NewMessageId() => MessageId.Create(Next("msg"));
            public EventId NewEventId() => EventId.Create(Next("evt"));
            public CorrelationId NewCorrelationId() => CorrelationId.Create(Next("corr"));
            public CausationId NewCausationId() => CausationId.Create(Next("caus"));
        }
        public Rig With(TaskSnapshot s) { LoadResult = new TaskLoaded(s, LoadedToken); return this; }

        private sealed class Repo(Rig r) : ITaskRepository
        {
            public Task<TaskLoadResult> LoadAsync(TaskId taskId, CancellationToken cancellationToken = default)
            {
                r.Loads++;
                r.Log.Add("load");
                return Task.FromResult(r.LoadResult);
            }

            public Task<TaskSaveResult> SaveAsync(TaskSnapshot snapshot, StateRevisionToken expectedRevision, CancellationToken cancellationToken = default)
            {
                r.Log.Add("save");
                r.Saves.Add((snapshot, expectedRevision));
                return Task.FromResult<TaskSaveResult>(r.Conflict ? new TaskSaveConflict(snapshot.Id) : new TaskSaved(r.SavedToken));
            }

            public Task<TaskSaveResult> CreateAsync(TaskSnapshot snapshot, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        private sealed class BoundaryPort(Rig r) : ITaskControlBoundaryPort
        {
            public Task<SafePauseBoundaryResult> ConfirmSafePauseBoundaryAsync(TaskId taskId, ExecutionAttemptId activeAttempt, CancellationToken cancellationToken = default)
            {
                r.Log.Add("boundary");
                r.BoundaryCalls++;
                return Task.FromResult(r.BoundaryResult);
            }
        }

        private sealed class Clock(Rig r) : IClock
        {
            public Timestamp Now() { r.Log.Add("clock"); return r.Now; }
        }

        private sealed class Policy(Rig r) : IPolicyDecisionPort
        {
            public Task<PolicyDecision> DecideTaskControlAsync(TaskControlPolicyRequest request, CancellationToken cancellationToken = default)
            {
                r.Log.Add("policy");
                r.PolicyRequests.Add(request);
                return Task.FromResult(r.Decision);
            }
        }

        private sealed class Audit(Rig r) : IAuditPort
        {
            public Task<AuditIntentResult> RecordIntentAsync(AuditIntent intent, CancellationToken cancellationToken = default)
            {
                r.Log.Add("intent");
                r.Intents.Add(intent);
                return Task.FromResult(r.IntentResult);
            }

            public Task<AuditRecordResult> RecordCompletionAsync(AuditCompletionEvidence completion, CancellationToken cancellationToken = default)
            {
                r.Log.Add("completion");
                r.Completions.Add(completion);
                return Task.FromResult(r.CompletionResult);
            }

            public Task<AuditRecordResult> RecordGapIncidentAsync(AuditGapIncident incident, CancellationToken cancellationToken = default)
            {
                r.Log.Add("gap");
                r.Gaps.Add(incident);
                return Task.FromResult(r.GapResult);
            }
        }
    }

    private static TaskSnapshot In(TaskState s) => s.Name switch
    {
        "RUNNING" => new TaskSnapshot(Id, s, null, ExecutorReference.Create("exec"), ExecutionAttemptId.Create("att-1"), null),
        "WAITING" => new TaskSnapshot(Id, s, WaitReason.Dependency, null, null, null),
        _ => new TaskSnapshot(Id, s, null, null, null, null),
    };

    private static TaskControlRequest Req(ControlCommand c) => new(Id, c, Actor, Principal);

    private static async Task<(TaskControlResult Result, Rig Rig)> Run(TaskState state, ControlCommand c, Action<Rig>? tweak = null)
    {
        var rig = new Rig().With(In(state));
        tweak?.Invoke(rig);
        return (await rig.Service().ExecuteAsync(Req(c)), rig);
    }

    [Fact]
    public async Task Pause_ready_task_succeeds()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause);
        var applied = Assert.IsType<TaskControlResult.Applied>(r);
        Assert.Same(TaskState.Paused, applied.Task.State);
        Assert.Same(rig.SavedToken, applied.Revision);
        Assert.Contains(applied.Facts, f => f is ControlActionAccepted { Command: ControlCommand.Pause });
    }

    [Fact]
    public async Task Pause_running_task_honors_boundary_and_ends_the_attempt()
    {
        var (r, rig) = await Run(TaskState.Running, ControlCommand.Pause);
        var applied = Assert.IsType<TaskControlResult.Applied>(r);
        Assert.Same(TaskState.Paused, applied.Task.State);
        Assert.Null(applied.Task.ActiveAttempt);
        Assert.Equal(1, rig.BoundaryCalls);
        Assert.Same(AttemptTerminationReason.Paused, Assert.Single(applied.Task.EndedAttempts).Termination);
    }

    [Fact]
    public async Task Running_pause_with_boundary_not_reached_does_not_save()
    {
        var (r, rig) = await Run(TaskState.Running, ControlCommand.Pause, x => x.BoundaryResult = new SafePauseBoundaryResult.NotReached());
        Assert.IsType<TaskControlResult.SafeBoundaryNotReached>(r);
        Assert.Empty(rig.Saves);
        Assert.Equal(TaskControlAuditOutcome.SafeBoundaryNotReached, Assert.Single(rig.Completions).Outcome);
    }

    [Fact]
    public async Task Running_pause_with_boundary_unavailable_does_not_save()
    {
        var (r, rig) = await Run(TaskState.Running, ControlCommand.Pause, x => x.BoundaryResult = new SafePauseBoundaryResult.Unavailable());
        Assert.IsType<TaskControlResult.SafeBoundaryUnavailable>(r);
        Assert.Empty(rig.Saves);
        Assert.Equal(TaskControlAuditOutcome.SafeBoundaryUnavailable, Assert.Single(rig.Completions).Outcome);
    }

    [Theory]
    [InlineData("READY")]
    [InlineData("WAITING")]
    public async Task Non_running_pause_does_not_call_the_boundary_port(string state)
    {
        TaskState.TryParse(state, out var s);
        var (r, rig) = await Run(s!, ControlCommand.Pause, x => x.BoundaryResult = new SafePauseBoundaryResult.Unavailable());
        Assert.IsType<TaskControlResult.Applied>(r);
        Assert.Equal(0, rig.BoundaryCalls);
    }

    [Fact]
    public async Task Running_cancel_does_not_call_the_boundary_port()
    {
        var (r, rig) = await Run(TaskState.Running, ControlCommand.Cancel);
        Assert.IsType<TaskControlResult.Applied>(r);
        Assert.Equal(0, rig.BoundaryCalls);
    }

    [Fact]
    public async Task Running_pause_asks_the_boundary_port_after_policy_and_before_save()
    {
        var (r, rig) = await Run(TaskState.Running, ControlCommand.Pause);
        Assert.IsType<TaskControlResult.Applied>(r);
        Assert.True(rig.Log.IndexOf("policy") < rig.Log.IndexOf("boundary"));
        Assert.True(rig.Log.IndexOf("boundary") < rig.Log.IndexOf("save"));
    }

    [Fact]
    public async Task Every_durable_intent_is_followed_by_completion_in_every_outcome()
    {
        var cases = new (TaskState State, ControlCommand Cmd, Action<Rig> Tweak)[]
        {
            (TaskState.Ready, ControlCommand.Pause, _ => { }),
            (TaskState.Ready, ControlCommand.Pause, x => x.Decision = new PolicyDecision.Deny()),
            (TaskState.Ready, ControlCommand.Pause, x => x.Decision = new PolicyDecision.Unavailable()),
            (TaskState.Ready, ControlCommand.Resume, _ => { }),
            (TaskState.Paused, ControlCommand.Pause, _ => { }),
            (TaskState.Ready, ControlCommand.Pause, x => x.Conflict = true),
            (TaskState.Running, ControlCommand.Pause, x => x.BoundaryResult = new SafePauseBoundaryResult.NotReached()),
            (TaskState.Running, ControlCommand.Pause, x => x.BoundaryResult = new SafePauseBoundaryResult.Unavailable()),
        };
        foreach (var (state, cmd, tweak) in cases)
        {
            var (_, rig) = await Run(state, cmd, tweak);
            Assert.Single(rig.Intents);
            Assert.Single(rig.Completions);
            Assert.Empty(rig.Gaps);
            Assert.True(rig.Log.IndexOf("intent") < rig.Log.IndexOf("completion"));
        }
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("unavailable")]
    [InlineData("core")]
    [InlineData("conflict")]
    [InlineData("notapplicable")]
    [InlineData("boundary")]
    public async Task Completion_failure_in_a_non_mutating_outcome_is_visible_and_attempts_a_gap(string kind)
    {
        var (state, cmd) = kind switch
        {
            "core" => (TaskState.Paused, ControlCommand.Pause),
            "notapplicable" => (TaskState.Ready, ControlCommand.Resume),
            "boundary" => (TaskState.Running, ControlCommand.Pause),
            _ => (TaskState.Ready, ControlCommand.Pause),
        };
        var (r, rig) = await Run(state, cmd, x =>
        {
            x.CompletionResult = new AuditRecordResult.Unavailable();
            if (kind == "deny") x.Decision = new PolicyDecision.Deny();
            if (kind == "unavailable") x.Decision = new PolicyDecision.Unavailable();
            if (kind == "conflict") x.Conflict = true;
            if (kind == "boundary") x.BoundaryResult = new SafePauseBoundaryResult.NotReached();
        });
        Assert.Equal(TaskControlAuditStatus.GapRecorded, r.Audit);
        Assert.Single(rig.Gaps);
        Assert.Equal(kind == "conflict" ? 1 : 0, rig.Saves.Count);
        Assert.IsNotType<TaskControlResult.Applied>(r);
        Assert.IsNotType<TaskControlResult.AppliedWithAuditGap>(r);
    }

    [Fact]
    public async Task Unrecorded_gap_in_a_non_mutating_outcome_is_critical_without_changing_the_result()
    {
        var (r, _) = await Run(TaskState.Ready, ControlCommand.Pause, x =>
        {
            x.Decision = new PolicyDecision.Deny();
            x.CompletionResult = new AuditRecordResult.Unavailable();
            x.GapResult = new AuditRecordResult.Unavailable();
        });
        Assert.IsType<TaskControlResult.PolicyDenied>(r);
        Assert.Equal(TaskControlAuditStatus.GapUnrecorded, r.Audit);
    }

    [Fact]
    public async Task Closed_audit_status_is_reported_when_completion_is_recorded()
    {
        var (r, _) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.Decision = new PolicyDecision.Deny());
        Assert.Equal(TaskControlAuditStatus.Closed, r.Audit);
    }

    [Fact]
    public async Task Resume_paused_task_succeeds()
    {
        var (r, _) = await Run(TaskState.Paused, ControlCommand.Resume);
        Assert.Same(TaskState.Ready, Assert.IsType<TaskControlResult.Applied>(r).Task.State);
    }

    [Theory]
    [InlineData("READY")]
    [InlineData("RUNNING")]
    [InlineData("WAITING")]
    public async Task Resume_of_a_task_that_is_not_paused_is_not_applicable_and_not_saved(string state)
    {
        TaskState.TryParse(state, out var s);
        var (r, rig) = await Run(s!, ControlCommand.Resume);
        Assert.Same(s, Assert.IsType<TaskControlResult.CommandNotApplicable>(r).State);
        Assert.Empty(rig.Saves);
        Assert.Equal(TaskControlAuditOutcome.CommandNotApplicable, Assert.Single(rig.Completions).Outcome);
    }

    [Theory]
    [InlineData("CREATED")]
    [InlineData("READY")]
    [InlineData("RUNNING")]
    [InlineData("WAITING")]
    [InlineData("PAUSED")]
    public async Task Cancel_succeeds_from_every_eligible_state(string state)
    {
        TaskState.TryParse(state, out var s);
        var (r, _) = await Run(s!, ControlCommand.Cancel);
        var applied = Assert.IsType<TaskControlResult.Applied>(r);
        Assert.Same(TaskState.Cancelled, applied.Task.State);
        if (s!.Name == "RUNNING")
            Assert.Same(AttemptTerminationReason.Cancelled, Assert.Single(applied.Task.EndedAttempts).Termination);
    }

    [Fact]
    public async Task Cancel_of_a_terminal_task_is_rejected_by_Core()
    {
        var (r, rig) = await Run(TaskState.Cancelled, ControlCommand.Cancel);
        Assert.IsType<TaskControlResult.CoreRejected>(r);
        Assert.Empty(rig.Saves);
        Assert.Equal(TaskControlAuditOutcome.CoreRejected, Assert.Single(rig.Completions).Outcome);
    }

    [Fact]
    public async Task Policy_deny_does_not_save_and_records_completion()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.Decision = new PolicyDecision.Deny());
        Assert.IsType<TaskControlResult.PolicyDenied>(r);
        Assert.Empty(rig.Saves);
        Assert.Equal(TaskControlAuditOutcome.PolicyDenied, Assert.Single(rig.Completions).Outcome);
    }

    [Fact]
    public async Task Policy_unavailable_does_not_save_and_fails_closed()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.Decision = new PolicyDecision.Unavailable());
        Assert.IsType<TaskControlResult.PolicyUnavailable>(r);
        Assert.Empty(rig.Saves);
        Assert.Equal(TaskControlAuditOutcome.PolicyUnavailable, Assert.Single(rig.Completions).Outcome);
    }

    [Fact]
    public async Task Audit_intent_unavailable_stops_before_policy_core_and_save()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.IntentResult = new AuditIntentResult.Unavailable());
        Assert.IsType<TaskControlResult.AuditUnavailableBeforeMutation>(r);
        Assert.Empty(rig.PolicyRequests);
        Assert.Empty(rig.Saves);
        Assert.Empty(rig.Completions);
        Assert.DoesNotContain("policy", rig.Log);
        Assert.DoesNotContain("save", rig.Log);
    }

    [Fact]
    public async Task Intent_is_recorded_before_policy_and_before_save()
    {
        var (_, rig) = await Run(TaskState.Ready, ControlCommand.Pause);
        Assert.True(rig.Log.IndexOf("intent") < rig.Log.IndexOf("policy"));
        Assert.True(rig.Log.IndexOf("policy") < rig.Log.IndexOf("save"));
        Assert.True(rig.Log.IndexOf("save") < rig.Log.IndexOf("completion"));
        Assert.True(rig.Log.IndexOf("load") < rig.Log.IndexOf("intent"));
    }

    [Fact]
    public async Task Missing_task_is_reported_without_audit_or_policy()
    {
        var rig = new Rig { LoadResult = new TaskNotFound(Id) };
        var r = await rig.Service().ExecuteAsync(Req(ControlCommand.Pause));
        Assert.Equal(Id, Assert.IsType<TaskControlResult.TaskNotFound>(r).TaskId);
        Assert.Empty(rig.Intents);
        Assert.Empty(rig.PolicyRequests);
    }

    [Fact]
    public async Task Core_rejection_does_not_save()
    {
        var (r, rig) = await Run(TaskState.Paused, ControlCommand.Pause);
        Assert.IsType<TaskControlResult.CoreRejected>(r);
        Assert.Empty(rig.Saves);
    }

    [Fact]
    public async Task Repository_conflict_is_reported_and_not_retried()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.Conflict = true);
        Assert.IsType<TaskControlResult.RepositoryConflict>(r);
        Assert.Single(rig.Saves);
        Assert.Equal(1, rig.Loads);
        Assert.Equal(TaskControlAuditOutcome.RepositoryConflict, Assert.Single(rig.Completions).Outcome);
    }

    [Fact]
    public async Task Save_receives_the_revision_that_was_loaded()
    {
        var (_, rig) = await Run(TaskState.Ready, ControlCommand.Pause);
        Assert.Same(rig.LoadedToken, Assert.Single(rig.Saves).Expected);
    }

    [Fact]
    public async Task Successful_save_attempts_completion_evidence()
    {
        var (_, rig) = await Run(TaskState.Ready, ControlCommand.Cancel);
        var c = Assert.Single(rig.Completions);
        Assert.Equal(TaskControlAuditOutcome.Applied, c.Outcome);
        Assert.Equal(IntentRef, c.Intent);
        Assert.Empty(rig.Gaps);
    }

    [Fact]
    public async Task Completion_failure_after_save_records_a_gap_and_keeps_the_change()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.CompletionResult = new AuditRecordResult.Unavailable());
        var gapResult = Assert.IsType<TaskControlResult.AppliedWithAuditGap>(r);
        Assert.Equal(TaskControlAuditStatus.GapRecorded, r.Audit);
        Assert.Same(TaskState.Paused, gapResult.Change.Task.State);
        Assert.Same(rig.SavedToken, gapResult.Change.Revision);
        var gap = Assert.Single(rig.Gaps);
        Assert.Equal(IntentRef, gap.Intent);
        Assert.Single(rig.Saves);
    }

    [Fact]
    public async Task Gap_failure_is_an_explicit_critical_result_and_nothing_is_rolled_back()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x =>
        {
            x.CompletionResult = new AuditRecordResult.Unavailable();
            x.GapResult = new AuditRecordResult.Unavailable();
        });
        Assert.IsType<TaskControlResult.AppliedWithUnrecordedAuditGap>(r);
        Assert.Single(rig.Saves);
        Assert.Single(rig.Gaps);
        Assert.Equal(1, rig.Log.Count(e => e == "save"));
    }

    [Fact]
    public async Task Decision_timestamp_comes_from_the_clock()
    {
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.Now = new Timestamp(777));
        Assert.Equal(new Timestamp(777), Assert.Single(rig.Intents).At);
        Assert.Contains(Assert.IsType<TaskControlResult.Applied>(r).Facts, f => f.OccurredAt == new Timestamp(777));
    }

    [Fact]
    public async Task Authorization_comes_only_from_the_policy_port_and_audit_intent_is_given_to_it()
    {
        var other = EvidenceReference.Create("auth-from-policy");
        var (r, rig) = await Run(TaskState.Ready, ControlCommand.Pause, x => x.Decision = new PolicyDecision.Allow(other));
        Assert.IsType<TaskControlResult.Applied>(r);
        var p = Assert.Single(rig.PolicyRequests);
        Assert.Equal(IntentRef, p.AuditIntent);
        Assert.Equal(ControlCommand.Pause, p.Command);
    }

    [Fact]
    public void Callers_cannot_inject_authorization_or_timestamps_or_target_state()
    {
        Assert.Equal(
            ["Actor", "Causation", "Command", "Correlation", "InitiatingPrincipal", "TaskId"],
            typeof(TaskControlRequest).GetProperties().Select(p => p.Name).Order().ToArray());
        var types = typeof(TaskControlRequest).GetProperties().Select(p => p.PropertyType);
        Assert.DoesNotContain(typeof(Timestamp), types);
        Assert.DoesNotContain(typeof(TransitionContext), types);
        Assert.DoesNotContain(typeof(TaskState), types);
        Assert.DoesNotContain(typeof(PolicyDecision), types);
        Assert.DoesNotContain(typeof(EvidenceReference), types);
        Assert.DoesNotContain(typeof(SafePauseBoundaryResult), types);
        Assert.DoesNotContain(typeof(TaskControlService).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            m => m.GetParameters().Any(p => p.ParameterType == typeof(TransitionContext) || p.ParameterType == typeof(Timestamp)));
    }

    [Fact]
    public async Task Undefined_command_is_a_programming_error()
    {
        var rig = new Rig().With(In(TaskState.Ready));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Service().ExecuteAsync(Req((ControlCommand)99)));
        Assert.Empty(rig.Log);
    }

    [Fact]
    public void Core_is_unchanged_and_does_not_know_the_new_application_types()
    {
        var core = typeof(TaskSnapshot).Assembly;
        Assert.DoesNotContain(core.GetReferencedAssemblies(), a => a.Name == "Jarvis.Application");
        Assert.DoesNotContain(core.GetExportedTypes(), t => t.Name.Contains("Audit") || t.Name.Contains("PolicyDecision"));
    }
}