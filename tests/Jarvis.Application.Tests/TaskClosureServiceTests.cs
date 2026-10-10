using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Application.TaskWorkflows;
using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Application.Tests;

public class TaskClosureServiceTests
{
    private static readonly TaskId Id = TaskId.Create("task-1");
    private static readonly OperationId OpId = OperationId.Create("op-1");
    private static readonly OperationAttemptId Attempt = OperationAttemptId.Create("oa-1");
    private static readonly ExecutionAttemptId Exec = ExecutionAttemptId.Create("att-1");
    private static readonly PrincipalId Principal = PrincipalId.Create("p1");
    private static readonly ActorIdentity Actor = ActorIdentity.ForAgent(AgentId.Create("agent-1"));
    private static readonly EvidenceReference Evidence = EvidenceReference.Create("result-evidence");

    private sealed class TaskToken : StateRevisionToken
    {
    }

    private sealed class OpToken : OperationRevisionToken
    {
    }

    private sealed class Rig
    {
        public readonly List<string> Log = [];
        public readonly TaskToken LoadedToken = new();
        public readonly TaskToken SavedToken = new();
        public TaskLoadResult TaskLoad = new TaskNotFound(Id);
        public OperationLoadResult OpLoad = new OperationNotFound(OpId);
        public OperationAttemptResult Reported = new OperationAttemptResult.Available(ExecutionResult.Success(), Evidence);
        public bool Conflict;
        public int? FailPublishAt;
        public Timestamp Now = new(1000);
        public readonly List<(TaskSnapshot Task, StateRevisionToken Expected)> Saves = [];
        public readonly List<ContractEnvelope> Published = [];
        public int PublishCalls;
        public int ResultCalls;
        public int Counter;

        public Rig With(TaskSnapshot task, Operation operation)
        {
            TaskLoad = new TaskLoaded(task, LoadedToken);
            OpLoad = new OperationLoaded(operation, new OpToken());
            return this;
        }

        public TaskClosureService Service()
        {
            var ids = new Ids(this);
            return new(new Tasks(this), new Operations(this), new ResultPort(this), new Clock(this), ids,
                new EventPublicationCoordinator(ids, new Materializer(), new Publisher(this)), EnvironmentReference.Create("env"));
        }

        private sealed class Tasks(Rig r) : ITaskRepository
        {
            public Task<TaskLoadResult> LoadAsync(TaskId taskId, CancellationToken cancellationToken = default) => Task.FromResult(r.TaskLoad);

            public Task<TaskSaveResult> SaveAsync(TaskSnapshot snapshot, StateRevisionToken expectedRevision, CancellationToken cancellationToken = default)
            {
                r.Log.Add("save");
                r.Saves.Add((snapshot, expectedRevision));
                return Task.FromResult<TaskSaveResult>(r.Conflict ? new TaskSaveConflict(snapshot.Id) : new TaskSaved(r.SavedToken));
            }

            public Task<TaskSaveResult> CreateAsync(TaskSnapshot snapshot, CancellationToken cancellationToken = default) => throw new InvalidOperationException("never");
        }

        private sealed class Operations(Rig r) : IOperationRepository
        {
            public Task<OperationLoadResult> LoadAsync(OperationId operationId, CancellationToken cancellationToken = default) => Task.FromResult(r.OpLoad);

            public Task<OperationSaveResult> CreateAsync(Operation operation, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException("closure never writes an Operation");

            public Task<OperationSaveResult> SaveAsync(Operation operation, OperationRevisionToken expectedOperationRevision, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException("closure never writes an Operation");
        }

        private sealed class ResultPort(Rig r) : IOperationAttemptResultPort
        {
            public Task<OperationAttemptResult> GetResultAsync(TaskId taskId, OperationId operationId, OperationAttemptId attemptId, CancellationToken cancellationToken = default)
            {
                r.ResultCalls++;
                Assert.Equal(Attempt, attemptId);
                return Task.FromResult(r.Reported);
            }
        }

        private sealed class Clock(Rig r) : IClock
        {
            public Timestamp Now() => r.Now;
        }

        private sealed class Materializer : IEventPayloadMaterializer
        {
            public Task<EventPayloadResult> MaterializeAsync(CoreFact fact, CancellationToken cancellationToken = default) =>
                Task.FromResult<EventPayloadResult>(new EventPayloadResult.Materialized(EnvelopePayload.ReferenceTo(PayloadReference.Create("p"))));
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
            public TaskId NewTaskId() => throw new InvalidOperationException("never");
            public ExecutionAttemptId NewExecutionAttemptId() => throw new InvalidOperationException("never");
            public OperationId NewOperationId() => throw new InvalidOperationException("never");
            public OperationAttemptId NewOperationAttemptId() => throw new InvalidOperationException("never");
            public MessageId NewMessageId() => MessageId.Create(Next("msg"));
            public EventId NewEventId() => EventId.Create(Next("evt"));
            public CorrelationId NewCorrelationId() => CorrelationId.Create(Next("corr"));
            public CausationId NewCausationId() => CausationId.Create(Next("caus"));
        }
    }

    private static TaskSnapshot Running() => new(Id, TaskState.Running, null, ExecutorReference.Create("host"), Exec, null);

    private static Operation Finished(ExecutionResult result) =>
        new(Id, OpId, [new CompletedOperationAttempt(Attempt, Exec, new Timestamp(1), new Timestamp(2), result)], null, null);

    private static CloseTaskForOperationRequest Req() => new(OpId, Actor, Principal);

    private static Rig For(ExecutionResult result) => new Rig { Reported = new OperationAttemptResult.Available(result, Evidence) }.With(Running(), Finished(result));

    [Fact]
    public async Task A_succeeded_operation_closes_the_task_as_succeeded_ending_the_attempt_and_releasing_the_executor()
    {
        var rig = For(ExecutionResult.Success());
        rig.Now = new Timestamp(4321);
        var r = Assert.IsType<TaskLifecycleResult.Closed>(await rig.Service().CloseAsync(Req()));
        Assert.Same(TaskState.Succeeded, r.Task.State);
        Assert.Null(r.Task.ActiveAttempt);
        Assert.Null(r.Task.Executor);
        var ended = Assert.Single(r.Task.EndedAttempts);
        Assert.Equal(Exec, ended.Id);
        Assert.Same(AttemptTerminationReason.Completed, ended.Termination);
        Assert.Same(rig.SavedToken, r.Revision);
        Assert.Same(rig.LoadedToken, Assert.Single(rig.Saves).Expected);
        Assert.Equal([typeof(ExecutionAttemptEnded), typeof(TaskStateChanged)], r.Facts.Select(f => f.GetType()).ToArray());
        var changed = r.Facts.OfType<TaskStateChanged>().Single();
        Assert.Same(TaskState.Running, changed.From);
        Assert.Same(TaskState.Succeeded, changed.To);
        Assert.Equal(Evidence, changed.Cause);
        Assert.All(r.Facts, f => Assert.Equal(new Timestamp(4321), f.OccurredAt));
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        Assert.True(rig.Log.IndexOf("save") < rig.Log.IndexOf("publish"));
        Assert.Equal(2, rig.Published.Count);
    }

    [Fact]
    public async Task A_permanent_failure_closes_the_task_as_failed_with_the_attempt_failure_termination()
    {
        var rig = For(ExecutionResult.Classified(FailureClass.PermanentFailure));
        var r = Assert.IsType<TaskLifecycleResult.Closed>(await rig.Service().CloseAsync(Req()));
        Assert.Same(TaskState.Failed, r.Task.State);
        Assert.Null(r.Task.ActiveAttempt);
        Assert.Null(r.Task.Executor);
        Assert.Same(AttemptTerminationReason.AttemptFailure, Assert.Single(r.Task.EndedAttempts).Termination);
        Assert.Equal(Evidence, r.Facts.OfType<TaskStateChanged>().Single().Cause);
    }

    [Theory]
    [InlineData("transient")]
    [InlineData("policy")]
    public async Task Retryable_failures_do_not_close_the_task(string kind)
    {
        var rig = For(ExecutionResult.Classified(kind == "transient" ? FailureClass.TransientFailure : FailureClass.PolicyFailure));
        var r = await rig.Service().CloseAsync(Req());
        Assert.Equal(ClosureBlocker.RetryStillPossible, Assert.IsType<TaskLifecycleResult.NotClosable>(r).Reason);
        Assert.Empty(rig.Saves);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.ResultCalls);
    }

    [Fact]
    public async Task An_unresolved_unknown_outcome_never_closes_the_task()
    {
        var rig = For(ExecutionResult.Classified(FailureClass.UnknownOutcome));
        var r = await rig.Service().CloseAsync(Req());
        Assert.Equal(ClosureBlocker.UnresolvedUnknownOutcome, Assert.IsType<TaskLifecycleResult.NotClosable>(r).Reason);
        Assert.Empty(rig.Saves);
    }

    [Fact]
    public async Task A_task_waiting_for_outcome_reconciliation_is_left_alone()
    {
        var waiting = new TaskSnapshot(Id, TaskState.Waiting, WaitReason.OutcomeReconciliation, null, null, [new EndedExecutionAttempt(Exec, AttemptTerminationReason.Waiting)]);
        var rig = new Rig().With(waiting, Finished(ExecutionResult.Classified(FailureClass.UnknownOutcome)));
        var r = await rig.Service().CloseAsync(Req());
        Assert.Same(TaskState.Waiting, Assert.IsType<TaskLifecycleResult.NotApplicable>(r).State);
        Assert.Empty(rig.Saves);
        Assert.Equal(0, rig.ResultCalls);
    }

    [Theory]
    [InlineData("SUCCEEDED")]
    [InlineData("FAILED")]
    [InlineData("CANCELLED")]
    public async Task A_terminal_task_is_never_resurrected_or_closed_again(string state)
    {
        TaskState.TryParse(state, out var s);
        var terminal = new TaskSnapshot(Id, s!, null, null, null, [new EndedExecutionAttempt(Exec, AttemptTerminationReason.Completed)]);
        var rig = new Rig().With(terminal, Finished(ExecutionResult.Success()));
        Assert.IsType<TaskLifecycleResult.NotApplicable>(await rig.Service().CloseAsync(Req()));
        Assert.Empty(rig.Saves);
    }

    [Fact]
    public async Task An_active_or_missing_attempt_blocks_closure()
    {
        var active = new Operation(Id, OpId, null, new ActiveOperationAttempt(Attempt, Exec, new Timestamp(1)), null);
        var rig = new Rig().With(Running(), active);
        Assert.Equal(ClosureBlocker.AttemptStillActive, Assert.IsType<TaskLifecycleResult.NotClosable>(await rig.Service().CloseAsync(Req())).Reason);

        var fresh = new Rig().With(Running(), Operation.Create(Id, OpId));
        Assert.Equal(ClosureBlocker.NoCompletedAttempt, Assert.IsType<TaskLifecycleResult.NotClosable>(await fresh.Service().CloseAsync(Req())).Reason);
        Assert.Empty(rig.Saves);
        Assert.Empty(fresh.Saves);
    }

    [Fact]
    public async Task Missing_records_and_an_inconsistent_pair_change_nothing()
    {
        Assert.IsType<TaskLifecycleResult.OperationNotFound>(await new Rig().Service().CloseAsync(Req()));
        var noTask = new Rig { OpLoad = new OperationLoaded(Finished(ExecutionResult.Success()), new OpToken()) };
        Assert.IsType<TaskLifecycleResult.TaskNotFound>(await noTask.Service().CloseAsync(Req()));

        var foreign = new TaskSnapshot(Id, TaskState.Running, null, ExecutorReference.Create("h"), ExecutionAttemptId.Create("unrelated"), null);
        var inconsistent = new Rig().With(foreign, Finished(ExecutionResult.Success()));
        Assert.IsType<TaskLifecycleResult.InconsistentTaskOperation>(await inconsistent.Service().CloseAsync(Req()));
        Assert.Empty(inconsistent.Saves);
    }

    [Theory]
    [InlineData("notready")]
    [InlineData("unavailable")]
    [InlineData("mismatch")]
    public async Task Without_confirmed_authoritative_evidence_the_task_is_not_closed(string kind)
    {
        var rig = For(ExecutionResult.Success());
        rig.Reported = kind switch
        {
            "notready" => new OperationAttemptResult.NotReady(),
            "unavailable" => new OperationAttemptResult.Unavailable(),
            _ => new OperationAttemptResult.Available(ExecutionResult.Classified(FailureClass.PermanentFailure), Evidence),
        };
        Assert.IsType<TaskLifecycleResult.ClosureEvidenceUnavailable>(await rig.Service().CloseAsync(Req()));
        Assert.Empty(rig.Saves);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task A_revision_conflict_is_reported_not_retried_and_publishes_nothing()
    {
        var rig = For(ExecutionResult.Success());
        rig.Conflict = true;
        var r = await rig.Service().CloseAsync(Req());
        Assert.IsType<TaskLifecycleResult.RepositoryConflict>(r);
        Assert.Single(rig.Saves);
        Assert.Equal(1, rig.ResultCalls);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Null(r.Publication);
    }

    [Fact]
    public async Task A_publication_failure_does_not_reopen_the_closed_task()
    {
        var rig = For(ExecutionResult.Success());
        rig.FailPublishAt = 0;
        var r = Assert.IsType<TaskLifecycleResult.Closed>(await rig.Service().CloseAsync(Req()));
        Assert.IsType<EventPublicationResult.Failed>(r.Publication);
        Assert.Same(TaskState.Succeeded, r.Task.State);
        Assert.Single(rig.Saves);
    }

    [Fact]
    public void Closure_changes_only_the_task_and_performs_no_side_effect()
    {
        var ctor = typeof(TaskClosureService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToArray();
        Assert.DoesNotContain(typeof(ICapabilityRuntimePort), ctor);
        Assert.DoesNotContain(typeof(ICapabilityPolicyDecisionPort), ctor);
        Assert.DoesNotContain(typeof(ICapabilityAuditPort), ctor);
        Assert.DoesNotContain(typeof(IOperationTaskCommitPort), ctor);
    }

    [Fact]
    public void The_request_carries_no_outcome_evidence_state_or_timestamp()
    {
        var types = typeof(CloseTaskForOperationRequest).GetProperties().Select(p => p.PropertyType).ToArray();
        Assert.DoesNotContain(typeof(EvidenceReference), types);
        Assert.DoesNotContain(typeof(ExecutionResult), types);
        Assert.DoesNotContain(typeof(TaskState), types);
        Assert.DoesNotContain(typeof(Timestamp), types);
        Assert.DoesNotContain(typeof(TaskId), types);
    }
}
