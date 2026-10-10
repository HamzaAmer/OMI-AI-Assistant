using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Application.TaskWorkflows;
using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.Tests;

public class TaskLifecycleServiceTests
{
    private static readonly TaskId Id = TaskId.Create("task-1");
    private static readonly PrincipalId Principal = PrincipalId.Create("p1");
    private static readonly ActorIdentity Actor = ActorIdentity.ForAgent(AgentId.Create("agent-1"));
    private static readonly EvidenceReference Cause = EvidenceReference.Create("cause-from-readiness-port");
    private static readonly ExecutorReference Executor = ExecutorReference.Create("exec-from-port");

    private sealed class Token : StateRevisionToken
    {
    }

    private sealed class Rig
    {
        public readonly List<string> Log = [];
        public readonly Token LoadedToken = new();
        public readonly Token SavedToken = new();
        public TaskLoadResult LoadResult = new TaskNotFound(Id);
        public bool Conflict;
        public Timestamp Now = new(500);
        public ExecutorAssignmentResult Assignment = new ExecutorAssignmentResult.Assigned(Executor);
        public ReadinessDecision Readiness = new ReadinessDecision.Ready(Cause);
        public int ReadinessCalls;
        public OperationRequirementResult Requirement = new OperationRequirementResult.Clear();
        public int RequirementCalls;
        public int ExecutorCalls;
        public readonly List<(TaskSnapshot Snapshot, StateRevisionToken? Expected)> Writes = [];
        public readonly List<ContractEnvelope> Published = [];
        public int PublishCalls;
        public int? FailPublishAt;
        public int? FailMaterializeAt;
        public int Counter;
        public int Materializations;

        public Rig With(TaskState state)
        {
            var snapshot = state.Name == "READY" || state.Name == "CREATED"
                ? new TaskSnapshot(Id, state, null, null, null, null)
                : throw new NotSupportedException(state.Name);
            LoadResult = new TaskLoaded(snapshot, LoadedToken);
            return this;
        }

        public TaskLifecycleService Service()
        {
            var ids = new Ids(this);
            return new(new Repo(this), new Clock(this), ids, new ReadinessPort(this), new RequirementPort(this), new Executors(this),
                new EventPublicationCoordinator(ids, new Materializer(this), new Publisher(this)), EnvironmentReference.Create("env-1"));
        }

        private sealed class Repo(Rig r) : ITaskRepository
        {
            public Task<TaskLoadResult> LoadAsync(TaskId taskId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("load");
                return Task.FromResult(r.LoadResult);
            }

            public Task<TaskSaveResult> SaveAsync(TaskSnapshot snapshot, StateRevisionToken expectedRevision, CancellationToken cancellationToken = default)
            {
                r.Log.Add("save");
                r.Writes.Add((snapshot, expectedRevision));
                return Task.FromResult<TaskSaveResult>(r.Conflict ? new TaskSaveConflict(snapshot.Id) : new TaskSaved(r.SavedToken));
            }

            public Task<TaskSaveResult> CreateAsync(TaskSnapshot snapshot, CancellationToken cancellationToken = default)
            {
                r.Log.Add("create");
                r.Writes.Add((snapshot, null));
                return Task.FromResult<TaskSaveResult>(r.Conflict ? new TaskSaveConflict(snapshot.Id) : new TaskSaved(r.SavedToken));
            }
        }

        private sealed class Clock(Rig r) : IClock
        {
            public Timestamp Now() { r.Log.Add("clock"); return r.Now; }
        }

        private sealed class ReadinessPort(Rig r) : ITaskReadinessDecisionPort
        {
            public Task<ReadinessDecision> DecideReadinessAsync(TaskSnapshot task, CancellationToken cancellationToken = default)
            {
                r.Log.Add("readiness");
                r.ReadinessCalls++;
                return Task.FromResult(r.Readiness);
            }
        }

        private sealed class RequirementPort(Rig r) : IOperationRequirementQueryPort
        {
            public Task<OperationRequirementResult> QueryAsync(TaskId taskId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("requirement");
                r.RequirementCalls++;
                return Task.FromResult(r.Requirement);
            }
        }

        private sealed class Executors(Rig r) : ITaskExecutorAssignmentPort
        {
            public Task<ExecutorAssignmentResult> AssignPrimaryExecutorAsync(TaskId taskId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("executor");
                r.ExecutorCalls++;
                return Task.FromResult(r.Assignment);
            }
        }

        private sealed class Materializer(Rig r) : IEventPayloadMaterializer
        {
            public Task<EventPayloadResult> MaterializeAsync(CoreFact fact, CancellationToken cancellationToken = default)
            {
                r.Log.Add("materialize");
                var call = r.Materializations++;
                return Task.FromResult<EventPayloadResult>(r.FailMaterializeAt == call
                    ? new EventPayloadResult.Failed()
                    : new EventPayloadResult.Materialized(EnvelopePayload.ReferenceTo(PayloadReference.Create($"p-{call}"))));
            }
        }

        private sealed class Publisher(Rig r) : IEventPublisher
        {
            public Task PublishAsync(ContractEnvelope envelope, CancellationToken cancellationToken = default)
            {
                r.Log.Add("publish");
                var call = r.PublishCalls++;
                if (r.FailPublishAt == call) throw new InvalidOperationException("down");
                r.Published.Add(envelope);
                return Task.CompletedTask;
            }
        }

        private sealed class Ids(Rig r) : IIdentityGenerator
        {
            private string Next(string kind) => $"{kind}-{++r.Counter}";
            public TaskId NewTaskId() { r.Log.Add("newTaskId"); return TaskId.Create("generated-task"); }
            public ExecutionAttemptId NewExecutionAttemptId() { r.Log.Add("newAttempt"); return ExecutionAttemptId.Create("generated-attempt"); }
            public OperationId NewOperationId() => OperationId.Create(Next("op"));
            public OperationAttemptId NewOperationAttemptId() => OperationAttemptId.Create(Next("oa"));
            public MessageId NewMessageId() => MessageId.Create(Next("msg"));
            public EventId NewEventId() => EventId.Create(Next("evt"));
            public CorrelationId NewCorrelationId() => CorrelationId.Create(Next("corr"));
            public CausationId NewCausationId() => CausationId.Create(Next("caus"));
        }
    }

    // ---- Create ----

    [Fact]
    public async Task Create_generates_id_and_time_stores_a_created_task_and_publishes_after_persistence()
    {
        var rig = new Rig { Now = new Timestamp(900) };
        var r = Assert.IsType<TaskLifecycleResult.Created>(await rig.Service().CreateAsync(new CreateTaskRequest(Actor, Principal)));
        Assert.Equal(TaskId.Create("generated-task"), r.Task.Id);
        Assert.Same(TaskState.Created, r.Task.State);
        Assert.Same(rig.SavedToken, r.Revision);
        Assert.Null(Assert.Single(rig.Writes).Expected);
        var fact = Assert.IsType<TaskCreated>(Assert.Single(r.Facts));
        Assert.Equal(new Timestamp(900), fact.OccurredAt);
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        Assert.True(rig.Log.IndexOf("create") < rig.Log.IndexOf("publish"));
        Assert.Equal(new Timestamp(900), Assert.Single(rig.Published).Timestamp);
    }

    [Fact]
    public void Requests_cannot_supply_identity_timestamp_executor_or_attempt()
    {
        var create = typeof(CreateTaskRequest).GetProperties().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["Actor", "Causation", "Correlation", "InitiatingPrincipal"], create);
        var start = typeof(StartTaskExecutionRequest).GetProperties().Select(p => p.PropertyType).ToArray();
        Assert.DoesNotContain(typeof(ExecutorReference), start);
        Assert.DoesNotContain(typeof(ExecutionAttemptId), start);
        Assert.DoesNotContain(typeof(Timestamp), start);
        var ready = typeof(MarkTaskReadyRequest).GetProperties().Select(p => p.PropertyType).ToArray();
        Assert.DoesNotContain(typeof(Timestamp), ready);
        Assert.DoesNotContain(typeof(EvidenceReference), ready);
        Assert.Equal(["Actor", "Causation", "Correlation", "InitiatingPrincipal", "TaskId"],
            typeof(MarkTaskReadyRequest).GetProperties().Select(p => p.Name).Order().ToArray());
    }

    [Fact]
    public async Task Create_conflict_is_reported_without_retry_or_publication()
    {
        var rig = new Rig { Conflict = true };
        var r = await rig.Service().CreateAsync(new CreateTaskRequest(Actor, Principal));
        Assert.IsType<TaskLifecycleResult.RepositoryConflict>(r);
        Assert.Null(r.Publication);
        Assert.Single(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.Materializations);
    }

    [Fact]
    public async Task Create_publication_failure_is_explicit_and_does_not_roll_back()
    {
        var rig = new Rig { FailPublishAt = 0 };
        var r = Assert.IsType<TaskLifecycleResult.Created>(await rig.Service().CreateAsync(new CreateTaskRequest(Actor, Principal)));
        Assert.IsType<EventPublicationResult.Failed>(r.Publication);
        Assert.Single(rig.Writes);
        Assert.Same(TaskState.Created, r.Task.State);
    }

    // ---- Ready ----

    private static MarkTaskReadyRequest ReadyReq() => new(Id, Actor, Principal);

    [Fact]
    public async Task Created_to_ready_succeeds_with_the_loaded_revision()
    {
        var rig = new Rig { Now = new Timestamp(321) }.With(TaskState.Created);
        var r = Assert.IsType<TaskLifecycleResult.MarkedReady>(await rig.Service().MarkReadyAsync(ReadyReq()));
        Assert.Same(TaskState.Ready, r.Task.State);
        Assert.Same(rig.SavedToken, r.Revision);
        Assert.Same(rig.LoadedToken, Assert.Single(rig.Writes).Expected);
        Assert.Contains(r.Facts, f => f is TaskStateChanged c && c.Cause == Cause && c.OccurredAt == new Timestamp(321));
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        Assert.True(rig.Log.IndexOf("save") < rig.Log.IndexOf("publish"));
    }

    [Fact]
    public async Task Ready_cause_comes_only_from_the_readiness_port_and_is_asked_before_core_and_save()
    {
        var other = EvidenceReference.Create("another-cause");
        var rig = new Rig { Readiness = new ReadinessDecision.Ready(other) }.With(TaskState.Created);
        var r = Assert.IsType<TaskLifecycleResult.MarkedReady>(await rig.Service().MarkReadyAsync(ReadyReq()));
        Assert.Contains(r.Facts, f => f is TaskStateChanged c && c.Cause == other);
        Assert.DoesNotContain(r.Facts, f => f is TaskStateChanged c && c.Cause == Cause);
        Assert.Equal(1, rig.ReadinessCalls);
        Assert.True(rig.Log.IndexOf("readiness") < rig.Log.IndexOf("save"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Not_ready_or_unavailable_readiness_changes_nothing(bool unavailable)
    {
        var rig = new Rig { Readiness = unavailable ? new ReadinessDecision.Unavailable() : new ReadinessDecision.NotReady() }.With(TaskState.Created);
        var r = await rig.Service().MarkReadyAsync(ReadyReq());
        if (unavailable) Assert.IsType<TaskLifecycleResult.ReadinessUnavailable>(r); else Assert.IsType<TaskLifecycleResult.NotReady>(r);
        Assert.Empty(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.Materializations);
        Assert.DoesNotContain("clock", rig.Log);
        Assert.Null(r.Publication);
    }

    [Fact]
    public async Task Non_created_task_does_not_call_the_readiness_port()
    {
        var rig = new Rig().With(TaskState.Ready);
        await rig.Service().MarkReadyAsync(ReadyReq());
        Assert.Equal(0, rig.ReadinessCalls);
    }

    [Fact]
    public async Task Start_and_create_do_not_use_the_readiness_port()
    {
        var rig = new Rig().With(TaskState.Ready);
        await rig.Service().StartExecutionAsync(StartReq());
        await rig.Service().CreateAsync(new CreateTaskRequest(Actor, Principal));
        Assert.Equal(0, rig.ReadinessCalls);
    }

    [Fact]
    public async Task Ready_of_a_non_created_task_is_rejected_without_save_or_publication()
    {
        var rig = new Rig().With(TaskState.Ready);
        var r = await rig.Service().MarkReadyAsync(ReadyReq());
        Assert.Same(TaskState.Ready, Assert.IsType<TaskLifecycleResult.NotApplicable>(r).State);
        Assert.Empty(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task Ready_of_a_missing_task_is_reported()
    {
        var rig = new Rig();
        Assert.IsType<TaskLifecycleResult.TaskNotFound>(await rig.Service().MarkReadyAsync(ReadyReq()));
        Assert.Empty(rig.Writes);
    }

    [Fact]
    public async Task Ready_conflict_is_not_retried_and_publishes_nothing()
    {
        var rig = new Rig { Conflict = true }.With(TaskState.Created);
        var r = await rig.Service().MarkReadyAsync(ReadyReq());
        Assert.IsType<TaskLifecycleResult.RepositoryConflict>(r);
        Assert.Single(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Null(r.Publication);
    }

    [Fact]
    public async Task Ready_does_not_use_the_executor_port()
    {
        var rig = new Rig().With(TaskState.Created);
        await rig.Service().MarkReadyAsync(ReadyReq());
        Assert.Equal(0, rig.ExecutorCalls);
    }

    // ---- Start ----

    private static StartTaskExecutionRequest StartReq() => new(Id, Actor, Principal);

    [Fact]
    public async Task Ready_to_running_uses_the_assigned_executor_and_a_generated_attempt()
    {
        var rig = new Rig { Now = new Timestamp(700) }.With(TaskState.Ready);
        var r = Assert.IsType<TaskLifecycleResult.Started>(await rig.Service().StartExecutionAsync(StartReq()));
        Assert.Same(TaskState.Running, r.Task.State);
        Assert.Equal(Executor, r.Task.Executor);
        Assert.Equal(ExecutionAttemptId.Create("generated-attempt"), r.Task.ActiveAttempt);
        Assert.Same(rig.LoadedToken, Assert.Single(rig.Writes).Expected);
        Assert.Same(rig.SavedToken, r.Revision);
        Assert.Contains(r.Facts, f => f is ExecutionAttemptStarted s && s.Executor == Executor && s.OccurredAt == new Timestamp(700));
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
    }

    [Fact]
    public async Task Start_publishes_only_after_save()
    {
        var rig = new Rig().With(TaskState.Ready);
        await rig.Service().StartExecutionAsync(StartReq());
        Assert.True(rig.Log.IndexOf("executor") < rig.Log.IndexOf("save"));
        Assert.True(rig.Log.IndexOf("save") < rig.Log.IndexOf("materialize"));
        Assert.True(rig.Log.IndexOf("materialize") < rig.Log.IndexOf("publish"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unavailable_or_rejected_assignment_changes_nothing(bool rejected)
    {
        var rig = new Rig { Assignment = rejected ? new ExecutorAssignmentResult.Rejected() : new ExecutorAssignmentResult.Unavailable() }.With(TaskState.Ready);
        var r = await rig.Service().StartExecutionAsync(StartReq());
        if (rejected) Assert.IsType<TaskLifecycleResult.ExecutorRejected>(r); else Assert.IsType<TaskLifecycleResult.ExecutorUnavailable>(r);
        Assert.Empty(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
        Assert.DoesNotContain("newAttempt", rig.Log);
        Assert.Null(r.Publication);
    }

    [Fact]
    public async Task Start_of_a_non_ready_task_is_rejected_without_calling_the_executor_port()
    {
        var rig = new Rig().With(TaskState.Created);
        var r = await rig.Service().StartExecutionAsync(StartReq());
        Assert.Same(TaskState.Created, Assert.IsType<TaskLifecycleResult.NotApplicable>(r).State);
        Assert.Equal(0, rig.ExecutorCalls);
        Assert.Empty(rig.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_is_blocked_by_an_unresolved_unknown_outcome_before_executor_and_attempt_id(bool queryUnavailable)
    {
        var rig = new Rig
        {
            Requirement = queryUnavailable ? new OperationRequirementResult.Unavailable() : new OperationRequirementResult.OutcomeReconciliationPending(),
        }.With(TaskState.Ready);
        var r = await rig.Service().StartExecutionAsync(StartReq());
        if (queryUnavailable) Assert.IsType<TaskLifecycleResult.ConsistencyQueryUnavailable>(r); else Assert.IsType<TaskLifecycleResult.OutcomeReconciliationPending>(r);
        Assert.Equal(1, rig.RequirementCalls);
        Assert.Equal(0, rig.ExecutorCalls);
        Assert.DoesNotContain("newAttempt", rig.Log);
        Assert.DoesNotContain("clock", rig.Log);
        Assert.Empty(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.Materializations);
        Assert.Null(r.Publication);
    }

    [Fact]
    public async Task Clear_requirement_allows_start_and_the_query_precedes_the_executor()
    {
        var rig = new Rig().With(TaskState.Ready);
        Assert.IsType<TaskLifecycleResult.Started>(await rig.Service().StartExecutionAsync(StartReq()));
        Assert.True(rig.Log.IndexOf("requirement") < rig.Log.IndexOf("executor"));
        Assert.True(rig.Log.IndexOf("requirement") < rig.Log.IndexOf("newAttempt"));
    }

    [Fact]
    public async Task Requirement_query_is_not_used_when_the_task_is_not_ready_nor_by_other_workflows()
    {
        var created = new Rig().With(TaskState.Created);
        await created.Service().StartExecutionAsync(StartReq());
        await created.Service().MarkReadyAsync(ReadyReq());
        await created.Service().CreateAsync(new CreateTaskRequest(Actor, Principal));
        Assert.Equal(0, created.RequirementCalls);
    }

    [Fact]
    public async Task Start_conflict_is_not_retried_and_publishes_nothing()
    {
        var rig = new Rig { Conflict = true }.With(TaskState.Ready);
        var r = await rig.Service().StartExecutionAsync(StartReq());
        Assert.IsType<TaskLifecycleResult.RepositoryConflict>(r);
        Assert.Single(rig.Writes);
        Assert.Equal(1, rig.ExecutorCalls);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task Start_publication_and_materialization_failures_do_not_roll_back()
    {
        var failedPublish = new Rig { FailPublishAt = 0 }.With(TaskState.Ready);
        var a = Assert.IsType<TaskLifecycleResult.Started>(await failedPublish.Service().StartExecutionAsync(StartReq()));
        Assert.IsType<EventPublicationResult.Failed>(a.Publication);
        Assert.Single(failedPublish.Writes);

        var failedMaterialize = new Rig { FailMaterializeAt = 0 }.With(TaskState.Ready);
        var b = Assert.IsType<TaskLifecycleResult.Started>(await failedMaterialize.Service().StartExecutionAsync(StartReq()));
        Assert.IsType<EventPublicationResult.MaterializationFailed>(b.Publication);
        Assert.Equal(0, failedMaterialize.PublishCalls);
        Assert.Same(TaskState.Running, b.Task.State);
    }

    [Fact]
    public async Task Start_does_not_register_an_operation_or_use_policy_or_audit()
    {
        var rig = new Rig().With(TaskState.Ready);
        var r = Assert.IsType<TaskLifecycleResult.Started>(await rig.Service().StartExecutionAsync(StartReq()));
        Assert.DoesNotContain(r.Facts, f => f.GetType().Namespace == "Jarvis.Core.Operations");
        var ctor = typeof(TaskLifecycleService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType);
        Assert.DoesNotContain(typeof(IPolicyDecisionPort), ctor);
        Assert.DoesNotContain(typeof(IAuditPort), ctor);
    }

    // ---- Correlation / causation ----

    [Fact]
    public async Task Correlation_and_causation_are_carried_separately_and_actor_stays_distinct_from_principal()
    {
        var corr = CorrelationId.Create("request-corr");
        var caus = CausationId.Create("request-caus");
        var rig = new Rig().With(TaskState.Ready);
        await rig.Service().StartExecutionAsync(StartReq() with { Correlation = corr, Causation = caus });
        Assert.NotEmpty(rig.Published);
        Assert.All(rig.Published, e =>
        {
            Assert.Equal(corr, e.Correlation);
            Assert.Equal(caus, e.Causation);
            Assert.Equal(Actor, e.Actor);
            Assert.Equal(Principal, e.InitiatingPrincipal);
            Assert.Null(e.Actor!.Principal);
        });
    }

    [Fact]
    public async Task Missing_correlation_is_established_and_absent_causation_stays_absent()
    {
        var rig = new Rig();
        await rig.Service().CreateAsync(new CreateTaskRequest(Actor, Principal));
        Assert.All(rig.Published, e =>
        {
            Assert.StartsWith("corr-", e.Correlation!.Value);
            Assert.Null(e.Causation);
        });
    }
}
