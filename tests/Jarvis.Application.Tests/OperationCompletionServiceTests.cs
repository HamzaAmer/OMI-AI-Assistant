using Jarvis.Application.Events;
using Jarvis.Application.OperationWorkflows;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Application.Tests;

public class OperationCompletionServiceTests
{
    private static readonly TaskId Id = TaskId.Create("task-1");
    private static readonly OperationId OpId = OperationId.Create("op-1");
    private static readonly OperationAttemptId OpAttempt = OperationAttemptId.Create("oa-active");
    private static readonly ExecutionAttemptId ExecAttempt = ExecutionAttemptId.Create("att-1");
    private static readonly PrincipalId Principal = PrincipalId.Create("p1");
    private static readonly ActorIdentity Actor = ActorIdentity.ForAgent(AgentId.Create("agent-1"));
    private static readonly EvidenceReference ResultEvidence = EvidenceReference.Create("result-evidence-from-port");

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
        public readonly TaskToken SavedTaskToken = new();
        public TaskLoadResult TaskLoad = new TaskNotFound(Id);
        public OperationLoadResult OpLoad = new OperationNotFound(OpId);
        public OperationAttemptResult Reported = new OperationAttemptResult.Available(ExecutionResult.Success(), ResultEvidence);
        public int ResultCalls;
        public Timestamp Now = new(900);
        public readonly List<(Operation Op, StateRevisionToken TaskRevision, OperationRevisionToken OpRevision)> OperationSaves = [];
        public readonly List<(Operation Op, TaskSnapshot Task, OperationRevisionToken OpRevision, StateRevisionToken TaskRevision)> Commits = [];
        public readonly List<(Operation Op, TaskSnapshot Task)> Stored = [];
        public readonly List<ContractEnvelope> Published = [];
        public int PublishCalls;
        public int? FailPublishAt;
        public int Materializations;
        public int Counter;
        public int TaskWrites;

        public Rig()
        {
            CurrentTaskToken = LoadedTaskToken;
            CurrentOpToken = LoadedOpToken;
        }

        public Rig With(TaskSnapshot task, Operation operation)
        {
            TaskLoad = new TaskLoaded(task, LoadedTaskToken);
            OpLoad = new OperationLoaded(operation, LoadedOpToken);
            return this;
        }

        public OperationCompletionService Service()
        {
            var ids = new Ids(this);
            return new(new Tasks(this), new Operations(this), new ResultPort(this), new CommitPort(this), new Clock(this), ids,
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
                r.TaskWrites++;
                r.Log.Add("TASK-SAVE");
                throw new InvalidOperationException("Completion must not save the Task separately.");
            }

            public Task<TaskSaveResult> CreateAsync(TaskSnapshot snapshot, CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException("never");
        }

        private sealed class Operations(Rig r) : IOperationRepository
        {
            public Task<OperationLoadResult> LoadAsync(OperationId operationId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("loadOperation");
                return Task.FromResult(r.OpLoad);
            }

            public Task<OperationSaveResult> CreateAsync(Operation operation, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException("never");

            public Task<OperationSaveResult> SaveAsync(Operation operation, OperationRevisionToken expectedOperationRevision, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default)
            {
                r.Log.Add("saveOperation");
                r.OperationSaves.Add((operation, expectedTaskRevision, expectedOperationRevision));
                if (!ReferenceEquals(expectedTaskRevision, r.CurrentTaskToken)) return Task.FromResult<OperationSaveResult>(new TaskRevisionConflict(operation.TaskId));
                if (!ReferenceEquals(expectedOperationRevision, r.CurrentOpToken)) return Task.FromResult<OperationSaveResult>(new OperationConflict(operation.Id));
                return Task.FromResult<OperationSaveResult>(new OperationSaved(r.SavedOpToken));
            }
        }

        // Atomic: when either guard fails nothing at all is recorded in Stored.
        private sealed class CommitPort(Rig r) : IOperationTaskCommitPort
        {
            public Task<OperationTaskCommitResult> CommitAsync(Operation operation, TaskSnapshot task, OperationRevisionToken expectedOperationRevision, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default)
            {
                r.Log.Add("commit");
                r.Commits.Add((operation, task, expectedOperationRevision, expectedTaskRevision));
                if (!ReferenceEquals(expectedTaskRevision, r.CurrentTaskToken)) return Task.FromResult<OperationTaskCommitResult>(new OperationTaskCommitResult.TaskConflict());
                if (!ReferenceEquals(expectedOperationRevision, r.CurrentOpToken)) return Task.FromResult<OperationTaskCommitResult>(new OperationTaskCommitResult.OperationConflict());
                r.Stored.Add((operation, task));
                return Task.FromResult<OperationTaskCommitResult>(new OperationTaskCommitResult.Committed(r.SavedOpToken, r.SavedTaskToken));
            }
        }

        private sealed class ResultPort(Rig r) : IOperationAttemptResultPort
        {
            public Task<OperationAttemptResult> GetResultAsync(TaskId taskId, OperationId operationId, OperationAttemptId attemptId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("result");
                r.ResultCalls++;
                Assert.Equal(Id, taskId);
                Assert.Equal(OpId, operationId);
                Assert.Equal(OpAttempt, attemptId);
                return Task.FromResult(r.Reported);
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
                return Task.FromResult<EventPayloadResult>(new EventPayloadResult.Materialized(EnvelopePayload.ReferenceTo(PayloadReference.Create($"p-{call}"))));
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

    private static TaskSnapshot RunningTask() =>
        new(Id, TaskState.Running, null, ExecutorReference.Create("exec-1"), ExecAttempt, null);

    private static TaskSnapshot LateTask(TaskState state) =>
        state.Name == "WAITING"
            ? new TaskSnapshot(Id, state, WaitReason.Dependency, null, null, [new EndedExecutionAttempt(ExecAttempt, AttemptTerminationReason.Waiting)])
            : new TaskSnapshot(Id, state, null, null, null, [new EndedExecutionAttempt(ExecAttempt, AttemptTerminationReason.Paused)]);

    private static Operation InFlight() =>
        new(Id, OpId, null, new ActiveOperationAttempt(OpAttempt, ExecAttempt, new Timestamp(1)), null);

    private static CompleteActiveOperationAttemptRequest Req() => new(OpId, Actor, Principal);

    private static Rig Known() => new Rig().With(RunningTask(), InFlight());

    private static Rig Unknown() => new Rig { Reported = new OperationAttemptResult.Available(ExecutionResult.Classified(FailureClass.UnknownOutcome), ResultEvidence) }
        .With(RunningTask(), InFlight());

    // ---- Trusted result source ----

    [Fact]
    public void Request_cannot_supply_a_result_evidence_classification_or_identities()
    {
        Assert.Equal(["Actor", "Causation", "Correlation", "InitiatingPrincipal", "OperationId"],
            typeof(CompleteActiveOperationAttemptRequest).GetProperties().Select(p => p.Name).Order().ToArray());
        var types = typeof(CompleteActiveOperationAttemptRequest).GetProperties().Select(p => p.PropertyType).ToArray();
        Assert.DoesNotContain(typeof(ExecutionResult), types);
        Assert.DoesNotContain(typeof(FailureClass), types);
        Assert.DoesNotContain(typeof(EvidenceReference), types);
        Assert.DoesNotContain(typeof(Timestamp), types);
        Assert.DoesNotContain(typeof(TaskId), types);
        Assert.DoesNotContain(typeof(ExecutionAttemptId), types);
        Assert.DoesNotContain(typeof(OperationAttemptId), types);
    }

    [Fact]
    public async Task The_result_comes_only_from_the_result_port()
    {
        var rig = new Rig { Reported = new OperationAttemptResult.Available(ExecutionResult.Classified(FailureClass.PermanentFailure), ResultEvidence) }.With(RunningTask(), InFlight());
        var r = Assert.IsType<OperationWorkflowResult.Completed>(await rig.Service().CompleteActiveAttemptAsync(Req()));
        Assert.Same(FailureClass.PermanentFailure, r.Operation.CompletedAttempts[0].Result.Classification);
        Assert.Equal(1, rig.ResultCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Not_ready_or_unavailable_result_changes_nothing(bool unavailable)
    {
        var rig = new Rig { Reported = unavailable ? new OperationAttemptResult.Unavailable() : new OperationAttemptResult.NotReady() }.With(RunningTask(), InFlight());
        var r = await rig.Service().CompleteActiveAttemptAsync(Req());
        if (unavailable) Assert.IsType<OperationWorkflowResult.ResultUnavailable>(r); else Assert.IsType<OperationWorkflowResult.ResultNotReady>(r);
        Assert.Empty(rig.OperationSaves);
        Assert.Empty(rig.Commits);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.Materializations);
        Assert.Equal(1, rig.ResultCalls);
        Assert.DoesNotContain("clock", rig.Log);
        Assert.Null(r.Publication);
    }

    [Fact]
    public async Task Missing_operation_task_or_active_attempt_is_reported_before_the_result_port()
    {
        var noOp = new Rig();
        Assert.IsType<OperationWorkflowResult.OperationNotFound>(await noOp.Service().CompleteActiveAttemptAsync(Req()));
        var noTask = new Rig { OpLoad = new OperationLoaded(InFlight(), new OpToken()) };
        Assert.IsType<OperationWorkflowResult.TaskNotFound>(await noTask.Service().CompleteActiveAttemptAsync(Req()));
        var idle = new Rig().With(RunningTask(), Operation.Create(Id, OpId));
        Assert.IsType<OperationWorkflowResult.NoActiveAttempt>(await idle.Service().CompleteActiveAttemptAsync(Req()));
        Assert.Equal(0, idle.ResultCalls);
    }

    [Fact]
    public async Task Inconsistent_task_and_operation_are_rejected_by_core_semantics()
    {
        var foreign = new TaskSnapshot(Id, TaskState.Running, null, ExecutorReference.Create("e"), ExecutionAttemptId.Create("unrelated"), null);
        var rig = new Rig().With(foreign, InFlight());
        var r = await rig.Service().CompleteActiveAttemptAsync(Req());
        Assert.IsType<OperationWorkflowResult.CoreRejected>(r);
        Assert.Equal(0, rig.ResultCalls);
        Assert.Empty(rig.OperationSaves);
    }

    // ---- Known completion ----

    [Fact]
    public async Task Known_completion_stores_only_the_operation_with_both_revisions_and_leaves_the_task_alone()
    {
        var rig = Known();
        rig.Now = new Timestamp(1500);
        var r = Assert.IsType<OperationWorkflowResult.Completed>(await rig.Service().CompleteActiveAttemptAsync(Req()));
        var done = Assert.Single(r.Operation.CompletedAttempts);
        Assert.Equal(OpAttempt, done.Id);
        Assert.Equal(new Timestamp(1500), done.CompletedAt);
        Assert.Null(r.Operation.ActiveAttempt);
        var save = Assert.Single(rig.OperationSaves);
        Assert.Same(rig.LoadedOpToken, save.OpRevision);
        Assert.Same(rig.LoadedTaskToken, save.TaskRevision);
        Assert.Same(rig.SavedOpToken, r.Revision);
        Assert.Equal(0, rig.TaskWrites);
        Assert.Empty(rig.Commits);
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        var fact = Assert.IsType<OperationAttemptConcluded>(Assert.Single(r.Facts));
        Assert.Equal(OpAttempt, fact.AttemptId);
        Assert.True(rig.Log.IndexOf("saveOperation") < rig.Log.IndexOf("materialize"));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("transient")]
    [InlineData("policy")]
    [InlineData("permanent")]
    public async Task Known_outcomes_complete_without_a_task_change_and_without_retry(string kind)
    {
        ExecutionResult result = kind switch
        {
            "success" => ExecutionResult.Success(),
            "transient" => ExecutionResult.Classified(FailureClass.TransientFailure),
            "policy" => ExecutionResult.Classified(FailureClass.PolicyFailure),
            _ => ExecutionResult.Classified(FailureClass.PermanentFailure),
        };
        var rig = new Rig { Reported = new OperationAttemptResult.Available(result, ResultEvidence) }.With(RunningTask(), InFlight());
        var r = Assert.IsType<OperationWorkflowResult.Completed>(await rig.Service().CompleteActiveAttemptAsync(Req()));
        Assert.Null(r.Operation.ActiveAttempt);
        Assert.Single(r.Operation.CompletedAttempts);
        Assert.Equal(0, rig.TaskWrites);
        Assert.Single(rig.OperationSaves);
    }

    [Fact]
    public async Task Late_known_completion_is_accepted_after_the_parent_task_left_running()
    {
        foreach (var state in new[] { TaskState.Paused, TaskState.Waiting, TaskState.Ready })
        {
            var rig = new Rig().With(LateTask(state), InFlight());
            var r = Assert.IsType<OperationWorkflowResult.Completed>(await rig.Service().CompleteActiveAttemptAsync(Req()));
            Assert.Equal(0, rig.TaskWrites);
            Assert.Empty(rig.Commits);
            Assert.Same(rig.LoadedTaskToken, Assert.Single(rig.OperationSaves).TaskRevision);
            Assert.IsType<EventPublicationResult.Published>(r.Publication);
        }
    }

    [Fact]
    public async Task Known_completion_conflicts_are_not_retried_and_publish_nothing()
    {
        var staleTask = Known();
        staleTask.CurrentTaskToken = new TaskToken();
        var a = await staleTask.Service().CompleteActiveAttemptAsync(Req());
        Assert.IsType<OperationWorkflowResult.TaskRevisionConflict>(a);
        Assert.Single(staleTask.OperationSaves);
        Assert.Equal(0, staleTask.PublishCalls);
        Assert.Null(a.Publication);

        var staleOp = Known();
        staleOp.CurrentOpToken = new OpToken();
        var b = await staleOp.Service().CompleteActiveAttemptAsync(Req());
        Assert.IsType<OperationWorkflowResult.OperationConflict>(b);
        Assert.Single(staleOp.OperationSaves);
        Assert.Equal(0, staleOp.PublishCalls);
        Assert.Equal(1, staleOp.ResultCalls);
    }

    [Fact]
    public async Task Known_completion_publication_failure_does_not_roll_back()
    {
        var rig = Known();
        rig.FailPublishAt = 0;
        var r = Assert.IsType<OperationWorkflowResult.Completed>(await rig.Service().CompleteActiveAttemptAsync(Req()));
        Assert.IsType<EventPublicationResult.Failed>(r.Publication);
        Assert.Single(rig.OperationSaves);
    }

    // ---- Unknown Outcome ----

    [Fact]
    public async Task Unknown_outcome_moves_the_running_task_to_waiting_for_outcome_reconciliation_atomically()
    {
        var rig = Unknown();
        rig.Now = new Timestamp(2000);
        var r = Assert.IsType<OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation>(await rig.Service().CompleteActiveAttemptAsync(Req()));

        Assert.Same(TaskState.Waiting, r.Task.State);
        Assert.True(r.Task.WaitReason!.IsOutcomeReconciliation);
        Assert.Same(WaitReason.OutcomeReconciliation, r.Task.WaitReason);
        Assert.Null(r.Task.ActiveAttempt);
        Assert.Null(r.Task.Executor);
        var ended = Assert.Single(r.Task.EndedAttempts);
        Assert.Equal(ExecAttempt, ended.Id);
        Assert.Same(AttemptTerminationReason.Waiting, ended.Termination);
        Assert.True(r.Operation.HasUnresolvedUnknownOutcome);

        var commit = Assert.Single(rig.Commits);
        Assert.Same(r.Operation, commit.Op);
        Assert.Equal(r.Task, commit.Task);
        Assert.Same(rig.LoadedOpToken, commit.OpRevision);
        Assert.Same(rig.LoadedTaskToken, commit.TaskRevision);
        Assert.Same(rig.SavedOpToken, r.OperationRevision);
        Assert.Same(rig.SavedTaskToken, r.TaskRevision);

        Assert.DoesNotContain("saveOperation", rig.Log);
        Assert.DoesNotContain("TASK-SAVE", rig.Log);
        Assert.Equal(0, rig.TaskWrites);
        Assert.Empty(rig.OperationSaves);
    }

    [Fact]
    public async Task Unknown_outcome_uses_the_trusted_evidence_as_the_task_change_cause_and_one_timestamp()
    {
        var rig = Unknown();
        rig.Now = new Timestamp(3000);
        var r = Assert.IsType<OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation>(await rig.Service().CompleteActiveAttemptAsync(Req()));
        var changed = Assert.Single(r.Facts.OfType<TaskStateChanged>());
        Assert.Equal(ResultEvidence, changed.Cause);
        Assert.Same(TaskState.Running, changed.From);
        Assert.Same(TaskState.Waiting, changed.To);
        Assert.Same(WaitReason.OutcomeReconciliation, changed.WaitReason);
        Assert.All(r.Facts, f => Assert.Equal(new Timestamp(3000), f.OccurredAt));
    }

    [Fact]
    public async Task Unknown_outcome_publishes_operation_facts_then_task_facts_each_in_core_order()
    {
        var rig = Unknown();
        var r = Assert.IsType<OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation>(await rig.Service().CompleteActiveAttemptAsync(Req()));
        Assert.Equal(
            [typeof(OperationAttemptConcluded), typeof(UnknownOutcomeRecorded), typeof(ExecutionAttemptEnded), typeof(TaskStateChanged)],
            r.Facts.Select(f => f.GetType()).ToArray());
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        Assert.Equal(4, rig.Published.Count);
        Assert.Equal(r.Facts.Select(CoreFactEnvelopeMapper.ContractTypeOf), rig.Published.Select(e => e.ContractType!));
        Assert.True(rig.Log.IndexOf("commit") < rig.Log.IndexOf("materialize"));
    }

    [Fact]
    public async Task Task_conflict_commits_neither_aggregate_and_publishes_nothing_without_retry()
    {
        var rig = Unknown();
        rig.CurrentTaskToken = new TaskToken();
        var r = await rig.Service().CompleteActiveAttemptAsync(Req());
        Assert.IsType<OperationWorkflowResult.TaskRevisionConflict>(r);
        Assert.Single(rig.Commits);
        Assert.Empty(rig.Stored);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.Materializations);
        Assert.Null(r.Publication);
    }

    [Fact]
    public async Task Operation_conflict_commits_neither_aggregate_and_publishes_nothing_without_retry()
    {
        var rig = Unknown();
        rig.CurrentOpToken = new OpToken();
        var r = await rig.Service().CompleteActiveAttemptAsync(Req());
        Assert.IsType<OperationWorkflowResult.OperationConflict>(r);
        Assert.Single(rig.Commits);
        Assert.Empty(rig.Stored);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Fact]
    public async Task Publication_failure_never_rolls_back_the_atomic_commit()
    {
        var rig = Unknown();
        rig.FailPublishAt = 2;
        var r = Assert.IsType<OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation>(await rig.Service().CompleteActiveAttemptAsync(Req()));
        var failed = Assert.IsType<EventPublicationResult.Failed>(r.Publication);
        Assert.Equal(2, failed.PublishedCount);
        Assert.Single(rig.Stored);
        Assert.Single(rig.Commits);
    }

    [Fact]
    public async Task A_refused_task_transition_commits_nothing()
    {
        // A RUNNING Task that violates Core invariants (no executor) is refused by Core: nothing may be stored.
        var broken = new TaskSnapshot(Id, TaskState.Running, null, null, ExecAttempt, null);
        var rig = new Rig { Reported = new OperationAttemptResult.Available(ExecutionResult.Classified(FailureClass.UnknownOutcome), ResultEvidence) }
            .With(broken, InFlight());
        var r = await rig.Service().CompleteActiveAttemptAsync(Req());
        Assert.True(r is OperationWorkflowResult.ConsistencyRequirementRejected or OperationWorkflowResult.CoreRejected);
        Assert.Empty(rig.Commits);
        Assert.Empty(rig.OperationSaves);
        Assert.Equal(0, rig.PublishCalls);
    }

    [Theory]
    [InlineData("PAUSED")]
    [InlineData("WAITING")]
    [InlineData("READY")]
    public async Task Late_unknown_outcome_follows_core_no_task_requirement_and_keeps_the_operation_blocked(string state)
    {
        TaskState.TryParse(state, out var s);
        var rig = new Rig { Reported = new OperationAttemptResult.Available(ExecutionResult.Classified(FailureClass.UnknownOutcome), ResultEvidence) }
            .With(LateTask(s!), InFlight());
        var r = Assert.IsType<OperationWorkflowResult.CompletedWithUnreconciledOutcome>(await rig.Service().CompleteActiveAttemptAsync(Req()));
        Assert.True(r.Operation.HasUnresolvedUnknownOutcome);
        Assert.Empty(rig.Commits);
        Assert.Equal(0, rig.TaskWrites);
        Assert.Single(rig.OperationSaves);
        Assert.Null(OperationTaskConsistency.OutstandingRequirement(r.Operation, LateTask(s!)));
        Assert.Equal([typeof(OperationAttemptConcluded), typeof(UnknownOutcomeRecorded)], r.Facts.Select(f => f.GetType()).ToArray());
    }

    // ---- Boundary ----

    [Fact]
    public void Completion_adds_no_retry_reconciliation_policy_audit_or_capability_dependency()
    {
        var ctor = typeof(OperationCompletionService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToArray();
        Assert.DoesNotContain(typeof(IPolicyDecisionPort), ctor);
        Assert.DoesNotContain(typeof(IAuditPort), ctor);
        Assert.DoesNotContain(typeof(ITaskExecutorAssignmentPort), ctor);
        Assert.Equal(["CompleteActiveAttemptAsync"],
            typeof(OperationCompletionService).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly).Select(m => m.Name).ToArray());
        Assert.DoesNotContain(typeof(IOperationRetrySafetyPort), ctor);
        Assert.DoesNotContain(typeof(IOperationRetryPolicyPort), ctor);
        Assert.DoesNotContain(typeof(IOperationOutcomeReconciliationPort), ctor);
    }

    [Fact]
    public void Commit_port_contract_takes_both_aggregates_and_both_expected_tokens_and_lives_in_application()
    {
        var m = typeof(IOperationTaskCommitPort).GetMethod(nameof(IOperationTaskCommitPort.CommitAsync))!;
        var types = m.GetParameters().Select(p => p.ParameterType).ToArray();
        Assert.Contains(typeof(Operation), types);
        Assert.Contains(typeof(TaskSnapshot), types);
        Assert.Contains(typeof(OperationRevisionToken), types);
        Assert.Contains(typeof(StateRevisionToken), types);
        Assert.Same(typeof(IClock).Assembly, typeof(IOperationTaskCommitPort).Assembly);
        Assert.DoesNotContain(typeof(Operation).Assembly.GetExportedTypes(), t => t.Name.Contains("Commit"));
    }
}
