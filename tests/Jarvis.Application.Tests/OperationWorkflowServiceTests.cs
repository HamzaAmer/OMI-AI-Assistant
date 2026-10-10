using System.Reflection;
using Jarvis.Application.Events;
using Jarvis.Application.OperationWorkflows;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Application.Tests;

public class OperationWorkflowServiceTests
{
    private static readonly TaskId Id = TaskId.Create("task-1");
    private static readonly OperationId OpId = OperationId.Create("op-existing");
    private static readonly PrincipalId Principal = PrincipalId.Create("p1");
    private static readonly ActorIdentity Actor = ActorIdentity.ForAgent(AgentId.Create("agent-1"));
    private static readonly ExecutionAttemptId ActiveAttempt = ExecutionAttemptId.Create("att-from-task");

    private sealed class TaskToken : StateRevisionToken
    {
    }

    private sealed class OpToken : OperationRevisionToken
    {
    }

    private sealed class Rig
    {
        public readonly List<string> Log = [];
        public readonly TaskToken LoadedTaskToken = new();
        public TaskToken CurrentTaskToken;
        public readonly OpToken LoadedOpToken = new();
        public OpToken CurrentOpToken;
        public readonly OpToken SavedOpToken = new();
        public TaskLoadResult TaskLoad = new TaskNotFound(Id);
        public OperationLoadResult OpLoad = new OperationNotFound(OpId);
        public bool OperationAlreadyExists;
        public Timestamp Now = new(800);
        public readonly List<(Operation Op, StateRevisionToken TaskRevision, OperationRevisionToken? OpRevision)> Writes = [];
        public readonly List<ContractEnvelope> Published = [];
        public int PublishCalls;
        public int? FailPublishAt;
        public int? FailMaterializeAt;
        public int Materializations;
        public int Counter;
        public int TaskSaves;

        public Rig()
        {
            CurrentTaskToken = LoadedTaskToken;
            CurrentOpToken = LoadedOpToken;
        }

        public Rig WithTask(TaskSnapshot snapshot)
        {
            TaskLoad = new TaskLoaded(snapshot, LoadedTaskToken);
            return this;
        }

        public Rig WithOperation(Operation operation)
        {
            OpLoad = new OperationLoaded(operation, LoadedOpToken);
            return this;
        }

        public OperationWorkflowService Service()
        {
            var ids = new Ids(this);
            return new(new Tasks(this), new Operations(this), new Clock(this), ids,
                new EventPublicationCoordinator(ids, new Materializer(this), new Publisher(this)), EnvironmentReference.Create("env-1"));
        }

        private sealed class Tasks(Rig r) : ITaskRepository
        {
            public Task<TaskLoadResult> LoadAsync(TaskId taskId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("loadTask");
                return Task.FromResult(r.TaskLoad);
            }

            public Task<TaskSaveResult> SaveAsync(TaskSnapshot snapshot, StateRevisionToken expectedRevision, CancellationToken cancellationToken = default)
            {
                r.TaskSaves++;
                throw new InvalidOperationException("Operation workflows must not change the Task.");
            }

            public Task<TaskSaveResult> CreateAsync(TaskSnapshot snapshot, CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException("Operation workflows must not change the Task.");
        }

        // The fake enforces the port's atomic contract: the write succeeds only if the Task revision (and, for Save, the
        // Operation revision) it is handed is still the current one.
        private sealed class Operations(Rig r) : IOperationRepository
        {
            public Task<OperationLoadResult> LoadAsync(OperationId operationId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("loadOperation");
                return Task.FromResult(r.OpLoad);
            }

            public Task<OperationSaveResult> CreateAsync(Operation operation, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default)
            {
                r.Log.Add("createOperation");
                r.Writes.Add((operation, expectedTaskRevision, null));
                if (r.OperationAlreadyExists) return Task.FromResult<OperationSaveResult>(new OperationConflict(operation.Id));
                if (!ReferenceEquals(expectedTaskRevision, r.CurrentTaskToken)) return Task.FromResult<OperationSaveResult>(new TaskRevisionConflict(operation.TaskId));
                return Task.FromResult<OperationSaveResult>(new OperationSaved(r.SavedOpToken));
            }

            public Task<OperationSaveResult> SaveAsync(Operation operation, OperationRevisionToken expectedOperationRevision, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default)
            {
                r.Log.Add("saveOperation");
                r.Writes.Add((operation, expectedTaskRevision, expectedOperationRevision));
                if (!ReferenceEquals(expectedTaskRevision, r.CurrentTaskToken)) return Task.FromResult<OperationSaveResult>(new TaskRevisionConflict(operation.TaskId));
                if (!ReferenceEquals(expectedOperationRevision, r.CurrentOpToken)) return Task.FromResult<OperationSaveResult>(new OperationConflict(operation.Id));
                return Task.FromResult<OperationSaveResult>(new OperationSaved(r.SavedOpToken));
            }
        }

        private sealed class Clock(Rig r) : IClock
        {
            public Timestamp Now() { r.Log.Add("clock"); return r.Now; }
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
            public TaskId NewTaskId() => TaskId.Create(Next("task"));
            public ExecutionAttemptId NewExecutionAttemptId() => throw new InvalidOperationException("Operation workflows never mint execution attempts.");
            public OperationId NewOperationId() { r.Log.Add("newOperationId"); return OperationId.Create("generated-operation"); }
            public OperationAttemptId NewOperationAttemptId() { r.Log.Add("newAttemptId"); return OperationAttemptId.Create("generated-op-attempt"); }
            public MessageId NewMessageId() => MessageId.Create(Next("msg"));
            public EventId NewEventId() => EventId.Create(Next("evt"));
            public CorrelationId NewCorrelationId() => CorrelationId.Create(Next("corr"));
            public CausationId NewCausationId() => CausationId.Create(Next("caus"));
        }
    }

    private static TaskSnapshot RunningTask() =>
        new(Id, TaskState.Running, null, ExecutorReference.Create("exec-1"), ActiveAttempt, null);

    private static Rig Running() => new Rig().WithTask(RunningTask());

    private static Operation FreshOperation() => Operation.Create(Id, OpId);

    private static RegisterOperationRequest RegisterReq() => new(Id, Actor, Principal);

    private static StartFirstOperationAttemptRequest StartReq() => new(OpId, Actor, Principal);

    // ---- Repository boundary ----

    [Fact]
    public void Operation_revision_token_is_opaque_application_only_and_unknown_to_Core()
    {
        var t = typeof(OperationRevisionToken);
        Assert.True(t.IsAbstract);
        Assert.Same(typeof(object), t.BaseType);
        Assert.Empty(t.GetConstructors());
        Assert.Empty(t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Same(typeof(IClock).Assembly, t.Assembly);

        var core = typeof(Operation).Assembly;
        foreach (var type in core.GetExportedTypes())
            foreach (var m in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var types = m switch
                {
                    PropertyInfo p => [p.PropertyType],
                    FieldInfo f => [f.FieldType],
                    MethodBase b => b.GetParameters().Select(p => p.ParameterType).Append((b as MethodInfo)?.ReturnType ?? typeof(void)),
                    _ => [],
                };
                Assert.DoesNotContain(t, types);
                Assert.DoesNotContain(typeof(StateRevisionToken), types);
            }

        Assert.DoesNotContain(typeof(Operation).GetProperties(), p => p.PropertyType == t);
    }

    [Fact]
    public void Repository_contract_carries_the_task_revision_on_every_write()
    {
        var create = typeof(IOperationRepository).GetMethod(nameof(IOperationRepository.CreateAsync))!;
        Assert.Contains(create.GetParameters(), p => p.ParameterType == typeof(StateRevisionToken));
        var save = typeof(IOperationRepository).GetMethod(nameof(IOperationRepository.SaveAsync))!;
        Assert.Contains(save.GetParameters(), p => p.ParameterType == typeof(StateRevisionToken));
        Assert.Contains(save.GetParameters(), p => p.ParameterType == typeof(OperationRevisionToken));
        Assert.Same(typeof(IClock).Assembly, typeof(TaskRevisionConflict).Assembly);
        Assert.Empty(typeof(OperationLoadResult).GetConstructors());
        Assert.Empty(typeof(OperationSaveResult).GetConstructors());
    }

    // ---- Registration ----

    [Fact]
    public async Task Register_generates_the_operation_id_stores_it_with_the_loaded_task_revision_and_publishes()
    {
        var rig = Running();
        rig.Now = new Timestamp(1234);
        var r = Assert.IsType<OperationWorkflowResult.Registered>(await rig.Service().RegisterAsync(RegisterReq()));
        Assert.Equal(OperationId.Create("generated-operation"), r.Operation.Id);
        Assert.Equal(Id, r.Operation.TaskId);
        Assert.Same(rig.SavedOpToken, r.Revision);
        var write = Assert.Single(rig.Writes);
        Assert.Same(rig.LoadedTaskToken, write.TaskRevision);
        Assert.Null(write.OpRevision);
        var fact = Assert.IsType<OperationRegistered>(Assert.Single(r.Facts));
        Assert.Equal(new Timestamp(1234), fact.OccurredAt);
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        var envelope = Assert.Single(rig.Published);
        Assert.Equal(OperationId.Create("generated-operation"), envelope.Operation);
        Assert.Equal(Id, envelope.Task);
        Assert.True(rig.Log.IndexOf("createOperation") < rig.Log.IndexOf("publish"));
        Assert.Equal(0, rig.TaskSaves);
    }

    [Fact]
    public void Requests_cannot_supply_identities_timestamps_or_evidence()
    {
        Assert.Equal(["Actor", "Causation", "Correlation", "InitiatingPrincipal", "TaskId"],
            typeof(RegisterOperationRequest).GetProperties().Select(p => p.Name).Order().ToArray());
        Assert.Equal(["Actor", "Causation", "Correlation", "InitiatingPrincipal", "OperationId"],
            typeof(StartFirstOperationAttemptRequest).GetProperties().Select(p => p.Name).Order().ToArray());
        var all = typeof(RegisterOperationRequest).GetProperties().Concat(typeof(StartFirstOperationAttemptRequest).GetProperties()).Select(p => p.PropertyType).ToArray();
        Assert.DoesNotContain(typeof(Timestamp), all);
        Assert.DoesNotContain(typeof(ExecutionAttemptId), all);
        Assert.DoesNotContain(typeof(OperationAttemptId), all);
        Assert.DoesNotContain(typeof(EvidenceReference), all);
        Assert.DoesNotContain(typeof(ExecutorReference), all);
    }

    [Theory]
    [InlineData("READY")]
    [InlineData("CREATED")]
    [InlineData("WAITING")]
    public async Task Register_requires_a_running_task(string state)
    {
        TaskState.TryParse(state, out var s);
        var snapshot = s!.Name == "WAITING" ? new TaskSnapshot(Id, s, WaitReason.Dependency, null, null, null) : new TaskSnapshot(Id, s, null, null, null, null);
        var rig = new Rig().WithTask(snapshot);
        var r = await rig.Service().RegisterAsync(RegisterReq());
        Assert.Same(s, Assert.IsType<OperationWorkflowResult.TaskNotRunning>(r).State);
        Assert.Empty(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
        Assert.DoesNotContain("newOperationId", rig.Log);
    }

    [Fact]
    public async Task Register_of_a_missing_task_is_reported()
    {
        var rig = new Rig();
        Assert.IsType<OperationWorkflowResult.TaskNotFound>(await rig.Service().RegisterAsync(RegisterReq()));
        Assert.Empty(rig.Writes);
    }

    [Fact]
    public async Task Stale_task_revision_prevents_registration_without_retry_or_publication()
    {
        var rig = Running();
        rig.CurrentTaskToken = new TaskToken();
        var r = await rig.Service().RegisterAsync(RegisterReq());
        Assert.IsType<OperationWorkflowResult.TaskRevisionConflict>(r);
        Assert.Null(r.Publication);
        Assert.Single(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.Materializations);
        Assert.Equal(1, rig.Log.Count(e => e == "loadTask"));
    }

    [Fact]
    public async Task Operation_conflict_on_registration_is_not_retried_and_publishes_nothing()
    {
        var rig = Running();
        rig.OperationAlreadyExists = true;
        var r = await rig.Service().RegisterAsync(RegisterReq());
        Assert.IsType<OperationWorkflowResult.OperationConflict>(r);
        Assert.Single(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task Registration_publication_failure_does_not_roll_back()
    {
        var failedPublish = Running();
        failedPublish.FailPublishAt = 0;
        var a = Assert.IsType<OperationWorkflowResult.Registered>(await failedPublish.Service().RegisterAsync(RegisterReq()));
        Assert.IsType<EventPublicationResult.Failed>(a.Publication);
        Assert.Single(failedPublish.Writes);

        var failedPayload = Running();
        failedPayload.FailMaterializeAt = 0;
        var b = Assert.IsType<OperationWorkflowResult.Registered>(await failedPayload.Service().RegisterAsync(RegisterReq()));
        Assert.IsType<EventPublicationResult.MaterializationFailed>(b.Publication);
        Assert.Equal(0, failedPayload.PublishCalls);
    }

    // ---- First attempt start ----

    private static Rig StartRig() => Running().WithOperation(FreshOperation());

    [Fact]
    public async Task First_attempt_derives_task_from_operation_and_ids_from_task_and_generator()
    {
        var rig = StartRig();
        rig.Now = new Timestamp(4321);
        var r = Assert.IsType<OperationWorkflowResult.Started>(await rig.Service().StartFirstAttemptAsync(StartReq()));
        Assert.True(rig.Log.IndexOf("loadOperation") < rig.Log.IndexOf("loadTask"));
        var active = r.Operation.ActiveAttempt!;
        Assert.Equal(OperationAttemptId.Create("generated-op-attempt"), active.Id);
        Assert.Equal(ActiveAttempt, active.ExecutionAttemptId);
        var fact = Assert.IsType<OperationAttemptStarted>(Assert.Single(r.Facts));
        Assert.Equal(new Timestamp(4321), fact.OccurredAt);
        Assert.Equal(ActiveAttempt, fact.ExecutionAttemptId);
        Assert.Equal(OpId, fact.OperationId);
        Assert.Same(rig.SavedOpToken, r.Revision);
        Assert.Equal(0, rig.TaskSaves);
    }

    [Fact]
    public async Task First_attempt_save_receives_both_expected_revisions_and_publishes_afterwards()
    {
        var rig = StartRig();
        var r = Assert.IsType<OperationWorkflowResult.Started>(await rig.Service().StartFirstAttemptAsync(StartReq()));
        var write = Assert.Single(rig.Writes);
        Assert.Same(rig.LoadedTaskToken, write.TaskRevision);
        Assert.Same(rig.LoadedOpToken, write.OpRevision);
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        Assert.True(rig.Log.IndexOf("saveOperation") < rig.Log.IndexOf("materialize"));
        Assert.True(rig.Log.IndexOf("materialize") < rig.Log.IndexOf("publish"));
        Assert.Equal(OpId, Assert.Single(rig.Published).Operation);
    }

    [Fact]
    public async Task First_attempt_of_a_missing_operation_or_task_is_reported()
    {
        var noOp = new Rig();
        Assert.IsType<OperationWorkflowResult.OperationNotFound>(await noOp.Service().StartFirstAttemptAsync(StartReq()));
        Assert.DoesNotContain("loadTask", noOp.Log);

        var noTask = new Rig().WithOperation(FreshOperation());
        Assert.Equal(Id, Assert.IsType<OperationWorkflowResult.TaskNotFound>(await noTask.Service().StartFirstAttemptAsync(StartReq())).TaskId);
        Assert.Empty(noTask.Writes);
    }

    [Theory]
    [InlineData("READY")]
    [InlineData("PAUSED")]
    public async Task First_attempt_requires_a_running_task(string state)
    {
        TaskState.TryParse(state, out var s);
        var rig = new Rig().WithTask(new TaskSnapshot(Id, s!, null, null, null, null)).WithOperation(FreshOperation());
        var r = await rig.Service().StartFirstAttemptAsync(StartReq());
        Assert.Same(s, Assert.IsType<OperationWorkflowResult.TaskNotRunning>(r).State);
        Assert.Empty(rig.Writes);
        Assert.DoesNotContain("newAttemptId", rig.Log);
    }

    [Fact]
    public async Task First_attempt_enforces_task_operation_consistency()
    {
        var foreignTask = new TaskSnapshot(TaskId.Create("other-task"), TaskState.Running, null, ExecutorReference.Create("e"), ActiveAttempt, null);
        var rig = new Rig().WithTask(foreignTask).WithOperation(FreshOperation());
        var r = await rig.Service().StartFirstAttemptAsync(StartReq());
        Assert.IsType<OperationWorkflowResult.CoreRejected>(r);
        Assert.Empty(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task Only_the_first_attempt_is_started_here()
    {
        var rig = new Rig().WithTask(RunningTask());
        var active = new Operation(Id, OpId, null,
            new ActiveOperationAttempt(OperationAttemptId.Create("already"), ActiveAttempt, new Timestamp(1)), null);
        rig.WithOperation(active);
        var r = await rig.Service().StartFirstAttemptAsync(StartReq());
        Assert.IsType<OperationWorkflowResult.NotFirstAttempt>(r);
        Assert.Empty(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task Stale_task_revision_prevents_attempt_start_without_retry_or_publication()
    {
        var rig = StartRig();
        rig.CurrentTaskToken = new TaskToken();
        var r = await rig.Service().StartFirstAttemptAsync(StartReq());
        Assert.IsType<OperationWorkflowResult.TaskRevisionConflict>(r);
        Assert.Null(r.Publication);
        Assert.Single(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.Materializations);
        Assert.Equal(1, rig.Log.Count(e => e == "loadOperation"));
        Assert.Equal(1, rig.Log.Count(e => e == "loadTask"));
    }

    [Fact]
    public async Task Stale_operation_revision_prevents_attempt_start_without_retry_or_publication()
    {
        var rig = StartRig();
        rig.CurrentOpToken = new OpToken();
        var r = await rig.Service().StartFirstAttemptAsync(StartReq());
        Assert.IsType<OperationWorkflowResult.OperationConflict>(r);
        Assert.Null(r.Publication);
        Assert.Single(rig.Writes);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task Attempt_start_publication_failure_does_not_roll_back_and_is_explicit()
    {
        var rig = StartRig();
        rig.FailPublishAt = 0;
        var r = Assert.IsType<OperationWorkflowResult.Started>(await rig.Service().StartFirstAttemptAsync(StartReq()));
        Assert.IsType<EventPublicationResult.Failed>(r.Publication);
        Assert.Single(rig.Writes);
        Assert.NotNull(r.Operation.ActiveAttempt);
    }

    [Fact]
    public async Task Correlation_causation_actor_and_principal_stay_separate_on_published_events()
    {
        var corr = CorrelationId.Create("request-corr");
        var caus = CausationId.Create("request-caus");
        var rig = StartRig();
        await rig.Service().StartFirstAttemptAsync(StartReq() with { Correlation = corr, Causation = caus });
        Assert.NotEmpty(rig.Published);
        Assert.All(rig.Published, e =>
        {
            Assert.Equal(corr, e.Correlation);
            Assert.Equal(caus, e.Causation);
            Assert.Equal(Actor, e.Actor);
            Assert.Equal(Principal, e.InitiatingPrincipal);
            Assert.Null(e.Actor!.Principal);
        });

        var defaults = Running();
        await defaults.Service().RegisterAsync(RegisterReq());
        Assert.NotEmpty(defaults.Published);
        Assert.All(defaults.Published, e =>
        {
            Assert.StartsWith("corr-", e.Correlation!.Value);
            Assert.Null(e.Causation);
        });
    }

    [Fact]
    public void Workflow_uses_no_policy_audit_or_executor_ports_and_publishes_via_the_existing_coordinator()
    {
        var ctor = typeof(OperationWorkflowService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToArray();
        Assert.DoesNotContain(typeof(IPolicyDecisionPort), ctor);
        Assert.DoesNotContain(typeof(IAuditPort), ctor);
        Assert.DoesNotContain(typeof(ITaskExecutorAssignmentPort), ctor);
        Assert.Contains(typeof(EventPublicationCoordinator), ctor);
    }
}
