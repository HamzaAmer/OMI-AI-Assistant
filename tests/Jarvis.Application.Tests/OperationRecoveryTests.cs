using System.Reflection;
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
using Jarvis.Core.Reconciliation;

namespace Jarvis.Application.Tests;

public class OperationRecoveryTests
{
    private static readonly TaskId Id = TaskId.Create("task-1");
    private static readonly OperationId OpId = OperationId.Create("op-1");
    private static readonly OperationAttemptId FirstAttempt = OperationAttemptId.Create("oa-1");
    private static readonly ExecutionAttemptId ExecAttempt = ExecutionAttemptId.Create("att-1");
    private static readonly PrincipalId Principal = PrincipalId.Create("p1");
    private static readonly ActorIdentity Actor = ActorIdentity.ForAgent(AgentId.Create("agent-1"));
    private static readonly EvidenceReference ReconEvidence = EvidenceReference.Create("recon-evidence-from-port");
    private static readonly EvidenceReference SafeEvidence = EvidenceReference.Create("safe-evidence");
    private static readonly EvidenceReference PolicyEvidence = EvidenceReference.Create("policy-evidence");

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
        public OutcomeReconciliationResult Reconciliation = new OutcomeReconciliationResult.Resolved(ReconciliationDisposition.SafeFurtherExecution, ReconEvidence);
        public RetrySafetyResult Safety = new RetrySafetyResult.Safe(SafeEvidence);
        public RetryPolicyResult PolicyResult = new RetryPolicyResult.Eligible(PolicyEvidence);
        public int ReconciliationCalls;
        public int SafetyCalls;
        public int PolicyCalls;
        public int AttemptIdsGenerated;
        public Timestamp Now = new(900);
        public readonly List<(Operation Op, StateRevisionToken TaskRevision, OperationRevisionToken OpRevision)> OperationSaves = [];
        public readonly List<(Operation Op, TaskSnapshot Task, OperationRevisionToken OpRevision, StateRevisionToken TaskRevision)> Commits = [];
        public readonly List<ContractEnvelope> Published = [];
        public int PublishCalls;
        public int? FailPublishAt;
        public int Materializations;
        public int Counter;
        public int TaskWrites;
        public int LoadOperationCalls;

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

        private EventPublicationCoordinator Coordinator(Ids ids) =>
            new(ids, new Materializer(this), new Publisher(this));

        public OperationReconciliationService Reconciler()
        {
            var ids = new Ids(this);
            return new(new Tasks(this), new Operations(this), new ReconciliationPort(this), new CommitPort(this), new Clock(this), ids,
                Coordinator(ids), EnvironmentReference.Create("env-1"));
        }

        public OperationRetryService Retrier()
        {
            var ids = new Ids(this);
            return new(new Tasks(this), new Operations(this), new SafetyPort(this), new RetryPolicyPort(this), new Clock(this), ids,
                Coordinator(ids), EnvironmentReference.Create("env-1"));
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
                throw new InvalidOperationException("Must not save the Task separately.");
            }

            public Task<TaskSaveResult> CreateAsync(TaskSnapshot snapshot, CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException("never");
        }

        private sealed class Operations(Rig r) : IOperationRepository
        {
            public Task<OperationLoadResult> LoadAsync(OperationId operationId, CancellationToken cancellationToken = default)
            {
                r.LoadOperationCalls++;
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

        private sealed class CommitPort(Rig r) : IOperationTaskCommitPort
        {
            public Task<OperationTaskCommitResult> CommitAsync(Operation operation, TaskSnapshot task, OperationRevisionToken expectedOperationRevision, StateRevisionToken expectedTaskRevision, CancellationToken cancellationToken = default)
            {
                r.Log.Add("commit");
                r.Commits.Add((operation, task, expectedOperationRevision, expectedTaskRevision));
                if (!ReferenceEquals(expectedTaskRevision, r.CurrentTaskToken)) return Task.FromResult<OperationTaskCommitResult>(new OperationTaskCommitResult.TaskConflict());
                if (!ReferenceEquals(expectedOperationRevision, r.CurrentOpToken)) return Task.FromResult<OperationTaskCommitResult>(new OperationTaskCommitResult.OperationConflict());
                return Task.FromResult<OperationTaskCommitResult>(new OperationTaskCommitResult.Committed(r.SavedOpToken, r.SavedTaskToken));
            }
        }

        private sealed class ReconciliationPort(Rig r) : IOperationOutcomeReconciliationPort
        {
            public Task<OutcomeReconciliationResult> ReconcileAsync(TaskId taskId, OperationId operationId, OperationAttemptId unknownAttemptId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("reconcile");
                r.ReconciliationCalls++;
                Assert.Equal(FirstAttempt, unknownAttemptId);
                return Task.FromResult(r.Reconciliation);
            }
        }

        private sealed class SafetyPort(Rig r) : IOperationRetrySafetyPort
        {
            public Task<RetrySafetyResult> AssessAsync(TaskId taskId, OperationId operationId, OperationAttemptId failedAttemptId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("safety");
                r.SafetyCalls++;
                return Task.FromResult(r.Safety);
            }
        }

        private sealed class RetryPolicyPort(Rig r) : IOperationRetryPolicyPort
        {
            public Task<RetryPolicyResult> EvaluateAsync(TaskId taskId, OperationId operationId, OperationAttemptId failedAttemptId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("retryPolicy");
                r.PolicyCalls++;
                return Task.FromResult(r.PolicyResult);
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
            public OperationAttemptId NewOperationAttemptId() { r.AttemptIdsGenerated++; r.Log.Add("newAttemptId"); return OperationAttemptId.Create("generated-retry-attempt"); }
            public MessageId NewMessageId() => MessageId.Create(Next("msg"));
            public EventId NewEventId() => EventId.Create(Next("evt"));
            public CorrelationId NewCorrelationId() => CorrelationId.Create(Next("corr"));
            public CausationId NewCausationId() => CausationId.Create(Next("caus"));
        }
    }

    // ---- fixtures ----

    private static CompletedOperationAttempt Done(ExecutionResult result) =>
        new(FirstAttempt, ExecAttempt, new Timestamp(1), new Timestamp(2), result);

    private static Operation After(ExecutionResult result, ReconciliationDisposition? reconciled = null) =>
        new(Id, OpId, [Done(result)], null,
            reconciled is null ? null : [new OperationReconciliation(FirstAttempt, new ReconciliationDispositionEvidence(reconciled, EvidenceReference.Create("earlier")), new Timestamp(3))]);

    private static Operation Unknown() => After(ExecutionResult.Classified(FailureClass.UnknownOutcome));

    private static TaskSnapshot WaitingFor(WaitReason reason) =>
        new(Id, TaskState.Waiting, reason, null, null, [new EndedExecutionAttempt(ExecAttempt, AttemptTerminationReason.Waiting)]);

    private static TaskSnapshot Ready() =>
        new(Id, TaskState.Ready, null, null, null, [new EndedExecutionAttempt(ExecAttempt, AttemptTerminationReason.Paused)]);

    private static TaskSnapshot Running() =>
        new(Id, TaskState.Running, null, ExecutorReference.Create("exec-1"), ExecAttempt, null);

    private static ReconcileOutcomeRequest ReconReq() => new(OpId, Actor, Principal);

    private static StartRetryAttemptRequest RetryReq() => new(OpId, Actor, Principal);

    private static Rig ReconRig(TaskSnapshot task, Operation? op = null, ReconciliationDisposition? disposition = null)
    {
        var rig = new Rig().With(task, op ?? Unknown());
        if (disposition is not null) rig.Reconciliation = new OutcomeReconciliationResult.Resolved(disposition, ReconEvidence);
        return rig;
    }

    private static Rig RetryRig(Operation op) => new Rig().With(Running(), op);

    // ---- Reconciliation: trusted source ----

    [Fact]
    public void Requests_cannot_supply_disposition_evidence_state_timestamp_identities_or_retry_input()
    {
        foreach (var type in new[] { typeof(ReconcileOutcomeRequest), typeof(StartRetryAttemptRequest) })
        {
            Assert.Equal(["Actor", "Causation", "Correlation", "InitiatingPrincipal", "OperationId"],
                type.GetProperties().Select(p => p.Name).Order().ToArray());
            var types = type.GetProperties().Select(p => p.PropertyType).ToArray();
            Assert.DoesNotContain(typeof(ReconciliationDisposition), types);
            Assert.DoesNotContain(typeof(ReconciliationDispositionEvidence), types);
            Assert.DoesNotContain(typeof(EvidenceReference), types);
            Assert.DoesNotContain(typeof(TaskState), types);
            Assert.DoesNotContain(typeof(Timestamp), types);
            Assert.DoesNotContain(typeof(TaskId), types);
            Assert.DoesNotContain(typeof(OperationAttemptId), types);
            Assert.DoesNotContain(typeof(ExecutionAttemptId), types);
            Assert.DoesNotContain(typeof(FailureClass), types);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unresolved_or_unavailable_reconciliation_changes_nothing(bool unavailable)
    {
        var rig = ReconRig(WaitingFor(WaitReason.OutcomeReconciliation));
        rig.Reconciliation = unavailable ? new OutcomeReconciliationResult.Unavailable() : new OutcomeReconciliationResult.Unresolved();
        var r = await rig.Reconciler().ReconcileOutcomeAsync(ReconReq());
        if (unavailable) Assert.IsType<OperationWorkflowResult.ReconciliationUnavailable>(r); else Assert.IsType<OperationWorkflowResult.ReconciliationUnresolved>(r);
        Assert.Empty(rig.OperationSaves);
        Assert.Empty(rig.Commits);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.Materializations);
        Assert.DoesNotContain("clock", rig.Log);
        Assert.Null(r.Publication);
    }

    [Fact]
    public async Task A_resolved_report_that_is_not_a_resolving_disposition_is_treated_as_unresolved()
    {
        var rig = ReconRig(WaitingFor(WaitReason.OutcomeReconciliation), disposition: ReconciliationDisposition.Unresolved);
        Assert.IsType<OperationWorkflowResult.ReconciliationUnresolved>(await rig.Reconciler().ReconcileOutcomeAsync(ReconReq()));
        Assert.Empty(rig.Commits);
        Assert.Empty(rig.OperationSaves);
    }

    [Fact]
    public async Task Only_an_unresolved_unknown_outcome_is_reconciled_and_the_port_is_not_asked_otherwise()
    {
        foreach (var op in new[] { Operation.Create(Id, OpId), After(ExecutionResult.Success()), After(ExecutionResult.Classified(FailureClass.UnknownOutcome), ReconciliationDisposition.SafeFurtherExecution) })
        {
            var rig = ReconRig(Ready(), op);
            Assert.IsType<OperationWorkflowResult.NotAwaitingReconciliation>(await rig.Reconciler().ReconcileOutcomeAsync(ReconReq()));
            Assert.Equal(0, rig.ReconciliationCalls);
            Assert.Empty(rig.OperationSaves);
        }
    }

    [Fact]
    public async Task Missing_operation_or_task_and_inconsistency_are_reported()
    {
        Assert.IsType<OperationWorkflowResult.OperationNotFound>(await new Rig().Reconciler().ReconcileOutcomeAsync(ReconReq()));
        var noTask = new Rig { OpLoad = new OperationLoaded(Unknown(), new OpToken()) };
        Assert.IsType<OperationWorkflowResult.TaskNotFound>(await noTask.Reconciler().ReconcileOutcomeAsync(ReconReq()));
        var foreign = new TaskSnapshot(Id, TaskState.Running, null, ExecutorReference.Create("e"), ExecutionAttemptId.Create("unrelated"), null);
        var inconsistent = ReconRig(foreign);
        Assert.IsType<OperationWorkflowResult.CoreRejected>(await inconsistent.Reconciler().ReconcileOutcomeAsync(ReconReq()));
        Assert.Equal(0, inconsistent.ReconciliationCalls);
    }

    // ---- Reconciliation: task waiting for it -> disposition-driven transition, atomic ----

    [Theory]
    [InlineData("safe", "READY")]
    [InlineData("success", "SUCCEEDED")]
    [InlineData("terminal", "FAILED")]
    public async Task Waiting_task_follows_the_core_disposition_mapping_in_one_atomic_commit(string kind, string expected)
    {
        var disposition = kind switch
        {
            "safe" => ReconciliationDisposition.SafeFurtherExecution,
            "success" => ReconciliationDisposition.ConfirmedPreviousSuccess,
            _ => ReconciliationDisposition.TerminalUnrecoverableResult,
        };
        var rig = ReconRig(WaitingFor(WaitReason.OutcomeReconciliation), disposition: disposition);
        rig.Now = new Timestamp(5000);
        var r = Assert.IsType<OperationWorkflowResult.ReconciledWithTaskTransition>(await rig.Reconciler().ReconcileOutcomeAsync(ReconReq()));

        Assert.Equal(expected, r.Task.State.Name);
        Assert.False(r.Operation.HasUnresolvedUnknownOutcome);
        Assert.Equal(disposition, r.Operation.ReconciliationOf(FirstAttempt)!.Evidence.Disposition);
        Assert.Equal(ReconEvidence, r.Operation.ReconciliationOf(FirstAttempt)!.Evidence.Reference);

        var commit = Assert.Single(rig.Commits);
        Assert.Same(r.Operation, commit.Op);
        Assert.Equal(r.Task, commit.Task);
        Assert.Same(rig.LoadedOpToken, commit.OpRevision);
        Assert.Same(rig.LoadedTaskToken, commit.TaskRevision);
        Assert.Same(rig.SavedOpToken, r.OperationRevision);
        Assert.Same(rig.SavedTaskToken, r.TaskRevision);
        Assert.Empty(rig.OperationSaves);
        Assert.Equal(0, rig.TaskWrites);
        Assert.DoesNotContain("TASK-SAVE", rig.Log);

        Assert.Equal([typeof(OutcomeReconciliationRecorded), typeof(TaskStateChanged)], r.Facts.Select(f => f.GetType()).ToArray());
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        Assert.All(r.Facts, f => Assert.Equal(new Timestamp(5000), f.OccurredAt));
        Assert.True(rig.Log.IndexOf("commit") < rig.Log.IndexOf("materialize"));
    }

    [Fact]
    public async Task Reconciliation_never_starts_a_retry()
    {
        var rig = ReconRig(WaitingFor(WaitReason.OutcomeReconciliation));
        var r = Assert.IsType<OperationWorkflowResult.ReconciledWithTaskTransition>(await rig.Reconciler().ReconcileOutcomeAsync(ReconReq()));
        Assert.Null(r.Operation.ActiveAttempt);
        Assert.Equal(0, rig.AttemptIdsGenerated);
        Assert.DoesNotContain(r.Facts, f => f is OperationAttemptStarted);
        Assert.Equal(0, rig.SafetyCalls);
        Assert.Equal(0, rig.PolicyCalls);
    }

    [Fact]
    public async Task Conflicts_on_the_atomic_reconciliation_commit_store_nothing_publish_nothing_and_are_not_retried()
    {
        var staleTask = ReconRig(WaitingFor(WaitReason.OutcomeReconciliation));
        staleTask.CurrentTaskToken = new TaskToken();
        var a = await staleTask.Reconciler().ReconcileOutcomeAsync(ReconReq());
        Assert.IsType<OperationWorkflowResult.TaskRevisionConflict>(a);
        Assert.Single(staleTask.Commits);
        Assert.Equal(0, staleTask.PublishCalls);
        Assert.Equal(1, staleTask.LoadOperationCalls);

        var staleOp = ReconRig(WaitingFor(WaitReason.OutcomeReconciliation));
        staleOp.CurrentOpToken = new OpToken();
        var b = await staleOp.Reconciler().ReconcileOutcomeAsync(ReconReq());
        Assert.IsType<OperationWorkflowResult.OperationConflict>(b);
        Assert.Single(staleOp.Commits);
        Assert.Equal(0, staleOp.PublishCalls);
        Assert.Null(b.Publication);
    }

    [Fact]
    public async Task Publication_failure_never_rolls_back_the_reconciliation_commit()
    {
        var rig = ReconRig(WaitingFor(WaitReason.OutcomeReconciliation));
        rig.FailPublishAt = 1;
        var r = Assert.IsType<OperationWorkflowResult.ReconciledWithTaskTransition>(await rig.Reconciler().ReconcileOutcomeAsync(ReconReq()));
        Assert.IsType<EventPublicationResult.Failed>(r.Publication);
        Assert.Single(rig.Commits);
    }

    // ---- Reconciliation: task not waiting for it -> operation only ----

    [Theory]
    [InlineData("READY")]
    [InlineData("PAUSED")]
    [InlineData("WAITING_OTHER")]
    public async Task Task_not_waiting_for_reconciliation_is_left_unchanged_and_only_the_operation_is_saved(string state)
    {
        var task = state switch
        {
            "READY" => Ready(),
            "PAUSED" => new TaskSnapshot(Id, TaskState.Paused, null, null, null, [new EndedExecutionAttempt(ExecAttempt, AttemptTerminationReason.Paused)]),
            _ => WaitingFor(WaitReason.Dependency),
        };
        var rig = ReconRig(task);
        var r = Assert.IsType<OperationWorkflowResult.Reconciled>(await rig.Reconciler().ReconcileOutcomeAsync(ReconReq()));
        var save = Assert.Single(rig.OperationSaves);
        Assert.Same(rig.LoadedOpToken, save.OpRevision);
        Assert.Same(rig.LoadedTaskToken, save.TaskRevision);
        Assert.Empty(rig.Commits);
        Assert.Equal(0, rig.TaskWrites);
        Assert.Equal([typeof(OutcomeReconciliationRecorded)], r.Facts.Select(f => f.GetType()).ToArray());
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        Assert.Single(rig.Published);
    }

    [Fact]
    public async Task Operation_only_reconciliation_conflicts_are_not_retried()
    {
        var staleTask = ReconRig(Ready());
        staleTask.CurrentTaskToken = new TaskToken();
        Assert.IsType<OperationWorkflowResult.TaskRevisionConflict>(await staleTask.Reconciler().ReconcileOutcomeAsync(ReconReq()));
        Assert.Single(staleTask.OperationSaves);
        Assert.Equal(0, staleTask.PublishCalls);

        var staleOp = ReconRig(Ready());
        staleOp.CurrentOpToken = new OpToken();
        Assert.IsType<OperationWorkflowResult.OperationConflict>(await staleOp.Reconciler().ReconcileOutcomeAsync(ReconReq()));
        Assert.Single(staleOp.OperationSaves);
        Assert.Equal(0, staleOp.PublishCalls);
    }

    // ---- Retry ----

    [Fact]
    public async Task Transient_retry_uses_only_the_safety_port_and_never_the_policy_port()
    {
        var rig = RetryRig(After(ExecutionResult.Classified(FailureClass.TransientFailure)));
        rig.PolicyResult = new RetryPolicyResult.Denied();
        rig.Now = new Timestamp(7000);
        var r = Assert.IsType<OperationWorkflowResult.Started>(await rig.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.Equal(1, rig.SafetyCalls);
        Assert.Equal(0, rig.PolicyCalls);
        Assert.Equal(OpId, r.Operation.Id);
        Assert.Equal(OperationAttemptId.Create("generated-retry-attempt"), r.Operation.ActiveAttempt!.Id);
        Assert.Equal(ExecAttempt, r.Operation.ActiveAttempt!.ExecutionAttemptId);
        Assert.Single(r.Operation.CompletedAttempts);
        var write = Assert.Single(rig.OperationSaves);
        Assert.Same(rig.LoadedOpToken, write.OpRevision);
        Assert.Same(rig.LoadedTaskToken, write.TaskRevision);
        var fact = Assert.IsType<OperationAttemptStarted>(Assert.Single(r.Facts));
        Assert.Equal(new Timestamp(7000), fact.OccurredAt);
        Assert.IsType<EventPublicationResult.Published>(r.Publication);
        Assert.True(rig.Log.IndexOf("safety") < rig.Log.IndexOf("saveOperation"));
        Assert.True(rig.Log.IndexOf("saveOperation") < rig.Log.IndexOf("materialize"));
    }

    [Fact]
    public async Task Policy_retry_uses_only_the_retry_policy_port_and_never_the_safety_port()
    {
        var rig = RetryRig(After(ExecutionResult.Classified(FailureClass.PolicyFailure)));
        rig.Safety = new RetrySafetyResult.Unsafe();
        var r = Assert.IsType<OperationWorkflowResult.Started>(await rig.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.Equal(1, rig.PolicyCalls);
        Assert.Equal(0, rig.SafetyCalls);
        Assert.Equal(OpId, r.Operation.Id);
    }

    [Fact]
    public async Task Safe_evidence_cannot_authorize_a_policy_retry_and_policy_evidence_cannot_authorize_a_transient_retry()
    {
        var policyFailed = RetryRig(After(ExecutionResult.Classified(FailureClass.PolicyFailure)));
        policyFailed.Safety = new RetrySafetyResult.Safe(SafeEvidence);
        policyFailed.PolicyResult = new RetryPolicyResult.Denied();
        Assert.IsType<OperationWorkflowResult.RetryPolicyDenied>(await policyFailed.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.Empty(policyFailed.OperationSaves);

        var transientFailed = RetryRig(After(ExecutionResult.Classified(FailureClass.TransientFailure)));
        transientFailed.Safety = new RetrySafetyResult.Unsafe();
        transientFailed.PolicyResult = new RetryPolicyResult.Eligible(PolicyEvidence);
        Assert.IsType<OperationWorkflowResult.RetryUnsafe>(await transientFailed.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.Empty(transientFailed.OperationSaves);
        Assert.Equal(0, transientFailed.PolicyCalls);
    }

    [Theory]
    [InlineData("unsafe")]
    [InlineData("safetyUnavailable")]
    [InlineData("denied")]
    [InlineData("policyUnavailable")]
    public async Task Refused_or_unavailable_retry_evidence_changes_nothing(string kind)
    {
        var policy = kind is "denied" or "policyUnavailable";
        var rig = RetryRig(After(ExecutionResult.Classified(policy ? FailureClass.PolicyFailure : FailureClass.TransientFailure)));
        rig.Safety = kind == "unsafe" ? new RetrySafetyResult.Unsafe() : new RetrySafetyResult.Unavailable();
        rig.PolicyResult = kind == "denied" ? new RetryPolicyResult.Denied() : new RetryPolicyResult.Unavailable();
        var r = await rig.Retrier().StartRetryAttemptAsync(RetryReq());
        switch (kind)
        {
            case "unsafe": Assert.IsType<OperationWorkflowResult.RetryUnsafe>(r); break;
            case "safetyUnavailable": Assert.IsType<OperationWorkflowResult.RetrySafetyUnavailable>(r); break;
            case "denied": Assert.IsType<OperationWorkflowResult.RetryPolicyDenied>(r); break;
            default: Assert.IsType<OperationWorkflowResult.RetryPolicyUnavailable>(r); break;
        }

        Assert.Empty(rig.OperationSaves);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(0, rig.AttemptIdsGenerated);
        Assert.Null(r.Publication);
    }

    [Fact]
    public async Task Unreconciled_unknown_outcome_permanent_and_success_are_not_retried()
    {
        var unknown = RetryRig(Unknown());
        Assert.IsType<OperationWorkflowResult.OutcomeReconciliationRequired>(await unknown.Retrier().StartRetryAttemptAsync(RetryReq()));

        var permanent = RetryRig(After(ExecutionResult.Classified(FailureClass.PermanentFailure)));
        Assert.IsType<OperationWorkflowResult.RetryNotAllowed>(await permanent.Retrier().StartRetryAttemptAsync(RetryReq()));

        var success = RetryRig(After(ExecutionResult.Success()));
        Assert.IsType<OperationWorkflowResult.RetryNotAllowed>(await success.Retrier().StartRetryAttemptAsync(RetryReq()));

        var fresh = RetryRig(Operation.Create(Id, OpId));
        Assert.IsType<OperationWorkflowResult.RetryNotAllowed>(await fresh.Retrier().StartRetryAttemptAsync(RetryReq()));

        var terminal = RetryRig(After(ExecutionResult.Classified(FailureClass.UnknownOutcome), ReconciliationDisposition.TerminalUnrecoverableResult));
        Assert.IsType<OperationWorkflowResult.RetryNotAllowed>(await terminal.Retrier().StartRetryAttemptAsync(RetryReq()));

        foreach (var rig in new[] { unknown, permanent, success, fresh, terminal })
        {
            Assert.Empty(rig.OperationSaves);
            Assert.Equal(0, rig.PublishCalls);
            Assert.Equal(0, rig.AttemptIdsGenerated);
            Assert.Equal(0, rig.SafetyCalls + rig.PolicyCalls);
        }
    }

    [Fact]
    public async Task A_reconciled_safe_to_execute_again_outcome_can_be_retried_without_extra_evidence()
    {
        var rig = RetryRig(After(ExecutionResult.Classified(FailureClass.UnknownOutcome), ReconciliationDisposition.SafeFurtherExecution));
        var r = Assert.IsType<OperationWorkflowResult.Started>(await rig.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.Equal(0, rig.SafetyCalls + rig.PolicyCalls);
        Assert.Equal(OpId, r.Operation.Id);
    }

    [Fact]
    public async Task Retry_requires_a_running_task_no_active_attempt_and_known_operation_and_task()
    {
        Assert.IsType<OperationWorkflowResult.OperationNotFound>(await new Rig().Retrier().StartRetryAttemptAsync(RetryReq()));
        var noTask = new Rig { OpLoad = new OperationLoaded(After(ExecutionResult.Classified(FailureClass.TransientFailure)), new OpToken()) };
        Assert.IsType<OperationWorkflowResult.TaskNotFound>(await noTask.Retrier().StartRetryAttemptAsync(RetryReq()));

        var notRunning = new Rig().With(Ready(), After(ExecutionResult.Classified(FailureClass.TransientFailure)));
        Assert.IsType<OperationWorkflowResult.TaskNotRunning>(await notRunning.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.Equal(0, notRunning.SafetyCalls);

        var active = new Operation(Id, OpId, [Done(ExecutionResult.Classified(FailureClass.TransientFailure))],
            new ActiveOperationAttempt(OperationAttemptId.Create("oa-2"), ExecAttempt, new Timestamp(4)), null);
        var withActive = RetryRig(active);
        Assert.IsType<OperationWorkflowResult.ActiveAttemptExists>(await withActive.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.Equal(0, withActive.SafetyCalls);
        Assert.Empty(withActive.OperationSaves);
    }

    [Fact]
    public async Task Retry_uses_the_current_task_execution_attempt_after_a_task_level_restart()
    {
        var restarted = new TaskSnapshot(Id, TaskState.Running, null, ExecutorReference.Create("exec-2"), ExecutionAttemptId.Create("att-9"),
            [new EndedExecutionAttempt(ExecAttempt, AttemptTerminationReason.Paused)]);
        var rig = new Rig().With(restarted, After(ExecutionResult.Classified(FailureClass.TransientFailure)));
        var r = Assert.IsType<OperationWorkflowResult.Started>(await rig.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.Equal(ExecutionAttemptId.Create("att-9"), r.Operation.ActiveAttempt!.ExecutionAttemptId);
        Assert.Equal(ExecAttempt, r.Operation.CompletedAttempts[0].ExecutionAttemptId);
    }

    [Fact]
    public async Task Retry_conflicts_are_not_retried_reloaded_or_published()
    {
        var staleTask = RetryRig(After(ExecutionResult.Classified(FailureClass.TransientFailure)));
        staleTask.CurrentTaskToken = new TaskToken();
        var a = await staleTask.Retrier().StartRetryAttemptAsync(RetryReq());
        Assert.IsType<OperationWorkflowResult.TaskRevisionConflict>(a);
        Assert.Single(staleTask.OperationSaves);
        Assert.Equal(1, staleTask.LoadOperationCalls);
        Assert.Equal(1, staleTask.Log.Count(e => e == "loadTask"));
        Assert.Equal(0, staleTask.PublishCalls);
        Assert.Null(a.Publication);

        var staleOp = RetryRig(After(ExecutionResult.Classified(FailureClass.TransientFailure)));
        staleOp.CurrentOpToken = new OpToken();
        Assert.IsType<OperationWorkflowResult.OperationConflict>(await staleOp.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.Single(staleOp.OperationSaves);
        Assert.Equal(0, staleOp.PublishCalls);
    }

    [Fact]
    public async Task Retry_publication_failure_does_not_roll_back()
    {
        var rig = RetryRig(After(ExecutionResult.Classified(FailureClass.TransientFailure)));
        rig.FailPublishAt = 0;
        var r = Assert.IsType<OperationWorkflowResult.Started>(await rig.Retrier().StartRetryAttemptAsync(RetryReq()));
        Assert.IsType<EventPublicationResult.Failed>(r.Publication);
        Assert.Single(rig.OperationSaves);
    }

    // ---- Boundaries ----

    [Fact]
    public void Reconciliation_and_retry_are_separate_workflows_with_no_cross_dependency_and_no_capability_execution()
    {
        var recon = typeof(OperationReconciliationService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToArray();
        var retry = typeof(OperationRetryService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToArray();
        Assert.DoesNotContain(typeof(IOperationRetrySafetyPort), recon);
        Assert.DoesNotContain(typeof(IOperationRetryPolicyPort), recon);
        Assert.DoesNotContain(typeof(IOperationOutcomeReconciliationPort), retry);
        Assert.DoesNotContain(typeof(IOperationTaskCommitPort), retry);
        foreach (var ctor in new[] { recon, retry })
        {
            Assert.DoesNotContain(typeof(IPolicyDecisionPort), ctor);
            Assert.DoesNotContain(typeof(IAuditPort), ctor);
            Assert.DoesNotContain(typeof(ITaskExecutorAssignmentPort), ctor);
        }

        Assert.Equal(["ReconcileOutcomeAsync"],
            typeof(OperationReconciliationService).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).ToArray());
        Assert.Equal(["StartRetryAttemptAsync"],
            typeof(OperationRetryService).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).ToArray());
    }

    [Fact]
    public void Retry_evidence_ports_are_distinct_application_ports()
    {
        Assert.NotEqual(typeof(IOperationRetrySafetyPort), typeof(IOperationRetryPolicyPort));
        Assert.Same(typeof(IClock).Assembly, typeof(IOperationRetrySafetyPort).Assembly);
        Assert.Same(typeof(IClock).Assembly, typeof(IOperationRetryPolicyPort).Assembly);
        Assert.Same(typeof(IClock).Assembly, typeof(IOperationOutcomeReconciliationPort).Assembly);
        Assert.Same(typeof(IClock).Assembly, typeof(IOperationRequirementQueryPort).Assembly);
        Assert.DoesNotContain(typeof(Operation).Assembly.GetExportedTypes(), t => t.Name.Contains("Retry") && t.IsInterface);
    }
}
