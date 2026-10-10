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

namespace Jarvis.Application.Tests;

public class ProtectedCapabilityExecutionTests
{
    private static readonly TaskId Id = TaskId.Create("task-1");
    private static readonly OperationId OpId = OperationId.Create("op-1");
    private static readonly OperationAttemptId Attempt = OperationAttemptId.Create("oa-active");
    private static readonly ExecutionAttemptId ExecAttempt = ExecutionAttemptId.Create("att-1");
    private static readonly PrincipalId Principal = PrincipalId.Create("p1");
    private static readonly ActorIdentity Actor = ActorIdentity.ForAgent(AgentId.Create("agent-1"));
    private static readonly EvidenceReference IntentRef = EvidenceReference.Create("audit-intent-ref");
    private static readonly EvidenceReference AuthRef = EvidenceReference.Create("authorization-from-pdp");
    private static readonly EvidenceReference ExecEvidence = EvidenceReference.Create("execution-evidence-from-runtime");

    private sealed class TaskToken : StateRevisionToken
    {
    }

    private sealed class OpToken : OperationRevisionToken
    {
    }

    private sealed class Invocation : CapabilityInvocationReference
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
        public readonly Invocation TheInvocation = new();
        public CapabilityIntentResult Intent;
        public AuditIntentResult AuditIntentResult = new AuditIntentResult.Recorded(IntentRef);
        public AuditRecordResult CompletionResult = new AuditRecordResult.Recorded();
        public AuditRecordResult GapResult = new AuditRecordResult.Recorded();
        public CapabilityPolicyDecision Decision = new CapabilityPolicyDecision.Allow(AuthRef);
        public bool PolicyThrows;
        public CapabilityExecutionResult RuntimeAnswer = new CapabilityExecutionResult.Outcome(ExecutionResult.Success(), ExecEvidence);
        public bool RuntimeThrows;
        public bool RuntimeCancels;
        public bool PolicyCancels;
        public OperationAttemptResult Recoverable = new OperationAttemptResult.Unavailable();
        public Timestamp Now = new(900);
        public readonly List<CapabilityAuditIntent> Intents = [];
        public readonly List<CapabilityAuditCompletion> Completions = [];
        public readonly List<CapabilityAuditGapIncident> Gaps = [];
        public readonly List<CapabilityPolicyRequest> PolicyRequests = [];
        public readonly List<CapabilityExecutionRequest> RuntimeRequests = [];
        public readonly List<(Operation Op, StateRevisionToken TaskRevision, OperationRevisionToken OpRevision)> OperationSaves = [];
        public readonly List<(Operation Op, TaskSnapshot Task, OperationRevisionToken OpRevision, StateRevisionToken TaskRevision)> Commits = [];
        public readonly List<ContractEnvelope> Published = [];
        public int PublishCalls;
        public int Materializations;
        public int Counter;
        public int TaskWrites;
        public int LoadOperationCalls;
        public int AttemptIdsGenerated;
        public int IntentResolutions;

        public Rig()
        {
            CurrentTaskToken = LoadedTaskToken;
            CurrentOpToken = LoadedOpToken;
            Intent = new CapabilityIntentResult.Resolved(TheInvocation);
        }

        public Rig With(TaskSnapshot task, Operation operation)
        {
            TaskLoad = new TaskLoaded(task, LoadedTaskToken);
            OpLoad = new OperationLoaded(operation, LoadedOpToken);
            return this;
        }

        private EventPublicationCoordinator Coordinator(Ids ids) => new(ids, new Materializer(this), new Publisher(this));

        public ProtectedCapabilityExecutionService Protected()
        {
            var ids = new Ids(this);
            return new(new Tasks(this), new Operations(this), new CommitPort(this), new IntentPort(this), new CapabilityAudit(this),
                new CapabilityPolicy(this), new Runtime(this), new Clock(this), ids, Coordinator(ids), EnvironmentReference.Create("env-1"));
        }

        public OperationCompletionService Recovery()
        {
            var ids = new Ids(this);
            return new(new Tasks(this), new Operations(this), new ResultPort(this), new CommitPort(this), new Clock(this), ids,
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

        private sealed class IntentPort(Rig r) : IOperationCapabilityIntentPort
        {
            public Task<CapabilityIntentResult> ResolveAsync(TaskId taskId, OperationId operationId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("resolveIntent");
                r.IntentResolutions++;
                return Task.FromResult(r.Intent);
            }
        }

        private sealed class CapabilityAudit(Rig r) : ICapabilityAuditPort
        {
            public Task<AuditIntentResult> RecordIntentAsync(CapabilityAuditIntent intent, CancellationToken cancellationToken = default)
            {
                r.Log.Add("auditIntent");
                r.Intents.Add(intent);
                return Task.FromResult(r.AuditIntentResult);
            }

            public Task<AuditRecordResult> RecordCompletionAsync(CapabilityAuditCompletion completion, CancellationToken cancellationToken = default)
            {
                r.Log.Add("auditCompletion");
                r.Completions.Add(completion);
                return Task.FromResult(r.CompletionResult);
            }

            public Task<AuditRecordResult> RecordGapIncidentAsync(CapabilityAuditGapIncident incident, CancellationToken cancellationToken = default)
            {
                r.Log.Add("auditGap");
                r.Gaps.Add(incident);
                return Task.FromResult(r.GapResult);
            }
        }

        private sealed class CapabilityPolicy(Rig r) : ICapabilityPolicyDecisionPort
        {
            public Task<CapabilityPolicyDecision> DecideAsync(CapabilityPolicyRequest request, CancellationToken cancellationToken = default)
            {
                r.Log.Add("policy");
                r.PolicyRequests.Add(request);
                if (r.PolicyCancels) throw new OperationCanceledException(cancellationToken);
                if (r.PolicyThrows) throw new IOException("pdp down");
                return Task.FromResult(r.Decision);
            }
        }

        private sealed class Runtime(Rig r) : ICapabilityRuntimePort
        {
            public Task<CapabilityExecutionResult> ExecuteAsync(CapabilityExecutionRequest request, CancellationToken cancellationToken = default)
            {
                r.Log.Add("runtime");
                r.RuntimeRequests.Add(request);
                if (r.RuntimeCancels) throw new OperationCanceledException(cancellationToken);
                if (r.RuntimeThrows) throw new IOException("runtime fault");
                return Task.FromResult(r.RuntimeAnswer);
            }
        }

        private sealed class ResultPort(Rig r) : IOperationAttemptResultPort
        {
            public Task<OperationAttemptResult> GetResultAsync(TaskId taskId, OperationId operationId, OperationAttemptId attemptId, CancellationToken cancellationToken = default)
            {
                r.Log.Add("resultPort");
                Assert.Equal(Attempt, attemptId);
                return Task.FromResult(r.Recoverable);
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
                r.PublishCalls++;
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
            public OperationAttemptId NewOperationAttemptId() { r.AttemptIdsGenerated++; return OperationAttemptId.Create("must-not-happen"); }
            public MessageId NewMessageId() => MessageId.Create(Next("msg"));
            public EventId NewEventId() => EventId.Create(Next("evt"));
            public CorrelationId NewCorrelationId() => CorrelationId.Create(Next("corr"));
            public CausationId NewCausationId() => CausationId.Create(Next("caus"));
        }
    }

    // ---- fixtures ----

    private static TaskSnapshot Running() =>
        new(Id, TaskState.Running, null, ExecutorReference.Create("exec-1"), ExecAttempt, null);

    private static Operation InFlight() =>
        new(Id, OpId, null, new ActiveOperationAttempt(Attempt, ExecAttempt, new Timestamp(1)), null);

    private static ExecuteProtectedCapabilityRequest Req() => new(OpId, Actor, Principal);

    private static Rig Fresh() => new Rig().With(Running(), InFlight());

    private static CapabilityExecutionResult Outcome(ExecutionResult r) => new CapabilityExecutionResult.Outcome(r, ExecEvidence);

    // ---- invocation ----

    [Fact]
    public void Request_cannot_supply_invocation_attempt_authorization_audit_result_class_task_or_timestamp()
    {
        Assert.Equal(["Actor", "Causation", "Correlation", "InitiatingPrincipal", "OperationId"],
            typeof(ExecuteProtectedCapabilityRequest).GetProperties().Select(p => p.Name).Order().ToArray());
        var types = typeof(ExecuteProtectedCapabilityRequest).GetProperties().Select(p => p.PropertyType).ToArray();
        Assert.DoesNotContain(typeof(CapabilityInvocationReference), types);
        Assert.DoesNotContain(typeof(OperationAttemptId), types);
        Assert.DoesNotContain(typeof(EvidenceReference), types);
        Assert.DoesNotContain(typeof(ExecutionResult), types);
        Assert.DoesNotContain(typeof(FailureClass), types);
        Assert.DoesNotContain(typeof(TaskId), types);
        Assert.DoesNotContain(typeof(Timestamp), types);
    }

    [Fact]
    public void Invocation_reference_is_opaque_and_application_only()
    {
        var t = typeof(CapabilityInvocationReference);
        Assert.True(t.IsAbstract);
        Assert.Same(typeof(object), t.BaseType);
        Assert.Empty(t.GetConstructors());
        Assert.Empty(t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Same(typeof(IClock).Assembly, t.Assembly);
        Assert.DoesNotContain(typeof(Operation).Assembly.GetExportedTypes(), x => x.Name.StartsWith("CapabilityInvocation") || x.Name.Contains("CapabilityRuntime") || x.Name.Contains("CapabilityPolicy"));
    }

    [Fact]
    public async Task The_exact_same_invocation_reaches_audit_policy_and_runtime()
    {
        var rig = Fresh();
        await rig.Protected().ExecuteProtectedCapabilityAsync(Req());
        Assert.Same(rig.TheInvocation, Assert.Single(rig.Intents).Invocation);
        Assert.Same(rig.TheInvocation, Assert.Single(rig.PolicyRequests).Invocation);
        Assert.Same(rig.TheInvocation, Assert.Single(rig.RuntimeRequests).Invocation);
        Assert.Same(rig.TheInvocation, Assert.Single(rig.Completions).Invocation);
        Assert.Equal(1, rig.IntentResolutions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unresolved_invocation_means_no_audit_policy_runtime_or_mutation(bool unavailable)
    {
        var rig = Fresh();
        rig.Intent = unavailable ? new CapabilityIntentResult.Unavailable() : new CapabilityIntentResult.NotConfigured();
        var r = await rig.Protected().ExecuteProtectedCapabilityAsync(Req());
        if (unavailable) Assert.IsType<ProtectedExecutionResult.CapabilityIntentUnavailable>(r); else Assert.IsType<ProtectedExecutionResult.CapabilityNotConfigured>(r);
        Assert.Empty(rig.Intents);
        Assert.Empty(rig.PolicyRequests);
        Assert.Empty(rig.RuntimeRequests);
        Assert.Empty(rig.OperationSaves);
        Assert.Null(r.Audit);
    }

    // ---- preconditions ----

    [Fact]
    public async Task Missing_operation_task_inconsistency_no_active_attempt_and_non_running_task_stop_before_any_audit()
    {
        Assert.IsType<ProtectedExecutionResult.OperationNotFound>(await new Rig().Protected().ExecuteProtectedCapabilityAsync(Req()));
        var noTask = new Rig { OpLoad = new OperationLoaded(InFlight(), new OpToken()) };
        Assert.IsType<ProtectedExecutionResult.TaskNotFound>(await noTask.Protected().ExecuteProtectedCapabilityAsync(Req()));

        var foreign = new TaskSnapshot(Id, TaskState.Running, null, ExecutorReference.Create("e"), ExecutionAttemptId.Create("unrelated"), null);
        var inconsistent = new Rig().With(foreign, InFlight());
        Assert.IsType<ProtectedExecutionResult.InconsistentTaskOperation>(await inconsistent.Protected().ExecuteProtectedCapabilityAsync(Req()));

        var idle = new Rig().With(Running(), Operation.Create(Id, OpId));
        Assert.IsType<ProtectedExecutionResult.NoActiveAttempt>(await idle.Protected().ExecuteProtectedCapabilityAsync(Req()));

        var paused = new Rig().With(
            new TaskSnapshot(Id, TaskState.Paused, null, null, null, [new EndedExecutionAttempt(ExecAttempt, AttemptTerminationReason.Paused)]), InFlight());
        Assert.Same(TaskState.Paused, Assert.IsType<ProtectedExecutionResult.TaskNotRunning>(await paused.Protected().ExecuteProtectedCapabilityAsync(Req())).State);

        foreach (var rig in new[] { noTask, inconsistent, idle, paused })
        {
            Assert.Empty(rig.Intents);
            Assert.Empty(rig.RuntimeRequests);
            Assert.Equal(0, rig.IntentResolutions);
        }
    }

    // ---- audit ----

    [Fact]
    public async Task No_durable_audit_intent_means_no_policy_no_runtime_and_no_mutation()
    {
        var rig = Fresh();
        rig.AuditIntentResult = new AuditIntentResult.Unavailable();
        var r = await rig.Protected().ExecuteProtectedCapabilityAsync(Req());
        Assert.IsType<ProtectedExecutionResult.AuditUnavailableBeforeExecution>(r);
        Assert.Empty(rig.PolicyRequests);
        Assert.Empty(rig.RuntimeRequests);
        Assert.Empty(rig.Completions);
        Assert.Empty(rig.OperationSaves);
        Assert.Empty(rig.Commits);
        Assert.Null(r.Audit);
    }

    [Fact]
    public async Task Every_durable_intent_is_followed_by_exactly_one_completion_in_every_exit_path()
    {
        var cases = new (string Name, Action<Rig> Tweak)[]
        {
            ("executed", _ => { }),
            ("deny", x => x.Decision = new CapabilityPolicyDecision.Deny()),
            ("policyUnavailable", x => x.Decision = new CapabilityPolicyDecision.Unavailable()),
            ("policyThrows", x => x.PolicyThrows = true),
            ("runtimeUnavailable", x => x.RuntimeAnswer = new CapabilityExecutionResult.UnavailableBeforeExecution()),
            ("unknown", x => x.RuntimeAnswer = Outcome(ExecutionResult.Classified(FailureClass.UnknownOutcome))),
            ("conflict", x => x.CurrentTaskToken = new TaskToken()),
        };
        foreach (var (name, tweak) in cases)
        {
            var rig = Fresh();
            tweak(rig);
            await rig.Protected().ExecuteProtectedCapabilityAsync(Req());
            Assert.True(rig.Intents.Count == 1, name);
            Assert.True(rig.Completions.Count == 1, name);
            Assert.Empty(rig.Gaps);
            Assert.True(rig.Log.IndexOf("auditIntent") < rig.Log.IndexOf("auditCompletion"), name);
            Assert.Equal(IntentRef, rig.Completions[0].Intent);
        }
    }

    [Fact]
    public async Task Completion_failure_records_a_gap_and_gap_failure_is_explicit()
    {
        var gapRecorded = Fresh();
        gapRecorded.CompletionResult = new AuditRecordResult.Unavailable();
        var a = Assert.IsType<ProtectedExecutionResult.Executed>(await gapRecorded.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Equal(CapabilityAuditStatus.GapRecorded, a.Audit);
        Assert.Equal(IntentRef, Assert.Single(gapRecorded.Gaps).Intent);

        var gapLost = Fresh();
        gapLost.CompletionResult = new AuditRecordResult.Unavailable();
        gapLost.GapResult = new AuditRecordResult.Unavailable();
        var b = Assert.IsType<ProtectedExecutionResult.Executed>(await gapLost.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Equal(CapabilityAuditStatus.GapUnrecorded, b.Audit);
    }

    [Fact]
    public async Task Audit_failure_after_the_side_effect_never_discards_the_execution_outcome()
    {
        var rig = Fresh();
        rig.CompletionResult = new AuditRecordResult.Unavailable();
        rig.GapResult = new AuditRecordResult.Unavailable();
        var r = Assert.IsType<ProtectedExecutionResult.Executed>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.True(r.Execution.IsSuccess);
        Assert.Equal(ExecEvidence, r.ExecutionEvidence);
        Assert.IsType<OperationWorkflowResult.Completed>(r.Completion);
        Assert.Single(rig.OperationSaves);
        Assert.Equal(CapabilityAuditStatus.GapUnrecorded, r.Audit);
    }

    [Fact]
    public async Task Capability_audit_intent_binds_task_operation_attempt_invocation_actor_and_principal()
    {
        var rig = Fresh();
        rig.Now = new Timestamp(321);
        await rig.Protected().ExecuteProtectedCapabilityAsync(Req());
        var intent = Assert.Single(rig.Intents);
        Assert.Equal(Id, intent.TaskId);
        Assert.Equal(OpId, intent.OperationId);
        Assert.Equal(Attempt, intent.AttemptId);
        Assert.Equal(Actor, intent.Actor);
        Assert.Equal(Principal, intent.InitiatingPrincipal);
        Assert.Equal(new Timestamp(321), intent.At);
        Assert.NotEqual(typeof(IAuditPort), typeof(ICapabilityAuditPort));
    }

    // ---- policy ----

    [Fact]
    public async Task Policy_allow_evidence_reaches_the_runtime_unchanged_with_the_audit_intent_and_identities()
    {
        var rig = Fresh();
        await rig.Protected().ExecuteProtectedCapabilityAsync(Req());
        var policy = Assert.Single(rig.PolicyRequests);
        Assert.Equal(IntentRef, policy.AuditIntent);
        Assert.Equal(Attempt, policy.AttemptId);
        Assert.Equal(Id, policy.TaskId);
        Assert.Equal(OpId, policy.OperationId);
        var runtime = Assert.Single(rig.RuntimeRequests);
        Assert.Equal(AuthRef, runtime.Authorization);
        Assert.Equal(IntentRef, runtime.AuditIntent);
        Assert.Equal(Id, runtime.TaskId);
        Assert.Equal(OpId, runtime.OperationId);
        Assert.Equal(Attempt, runtime.AttemptId);
        Assert.Equal(Actor, runtime.Actor);
        Assert.Equal(Principal, runtime.InitiatingPrincipal);
        Assert.True(rig.Log.IndexOf("auditIntent") < rig.Log.IndexOf("policy"));
        Assert.True(rig.Log.IndexOf("policy") < rig.Log.IndexOf("runtime"));
    }

    [Fact]
    public async Task Policy_deny_never_calls_the_runtime_and_completes_the_attempt_as_a_core_policy_failure()
    {
        var rig = Fresh();
        rig.Decision = new CapabilityPolicyDecision.Deny();
        var r = Assert.IsType<ProtectedExecutionResult.PolicyDenied>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Empty(rig.RuntimeRequests);
        var done = Assert.IsType<OperationWorkflowResult.Completed>(r.Completion);
        var completed = Assert.Single(done.Operation.CompletedAttempts);
        Assert.Same(FailureClass.PolicyFailure, completed.Result.Classification);
        Assert.Null(completed.Result.ExternalEffect);
        Assert.Null(done.Operation.ActiveAttempt);
        Assert.Equal(CapabilityAuditOutcome.PolicyDenied, Assert.Single(rig.Completions).Outcome);
        Assert.Equal(CapabilityAuditStatus.Closed, r.Audit);
        Assert.IsType<EventPublicationResult.Published>(done.Publication);
        Assert.Equal(0, rig.AttemptIdsGenerated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Policy_unavailable_never_calls_the_runtime_and_leaves_the_attempt_active(bool throws)
    {
        var rig = Fresh();
        rig.Decision = new CapabilityPolicyDecision.Unavailable();
        rig.PolicyThrows = throws;
        var r = Assert.IsType<ProtectedExecutionResult.PolicyUnavailable>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Empty(rig.RuntimeRequests);
        Assert.Empty(rig.OperationSaves);
        Assert.Empty(rig.Commits);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(CapabilityAuditStatus.Closed, r.Audit);
        Assert.Equal(CapabilityAuditOutcome.PolicyUnavailable, Assert.Single(rig.Completions).Outcome);
    }

    // ---- runtime / PEP ----

    [Fact]
    public async Task Runtime_unavailable_before_execution_leaves_the_attempt_active_and_changes_nothing()
    {
        var rig = Fresh();
        rig.RuntimeAnswer = new CapabilityExecutionResult.UnavailableBeforeExecution();
        var r = Assert.IsType<ProtectedExecutionResult.RuntimeUnavailableBeforeExecution>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Empty(rig.OperationSaves);
        Assert.Empty(rig.Commits);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(CapabilityAuditOutcome.RuntimeUnavailableBeforeExecution, Assert.Single(rig.Completions).Outcome);
        Assert.Equal(CapabilityAuditStatus.Closed, r.Audit);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("transient")]
    [InlineData("policy")]
    [InlineData("permanent")]
    public async Task The_runtime_classification_is_applied_unchanged(string kind)
    {
        ExecutionResult result = kind switch
        {
            "success" => ExecutionResult.Success(),
            "transient" => ExecutionResult.Classified(FailureClass.TransientFailure),
            "policy" => ExecutionResult.Classified(FailureClass.PolicyFailure),
            _ => ExecutionResult.Classified(FailureClass.PermanentFailure),
        };
        var rig = Fresh();
        rig.RuntimeAnswer = Outcome(result);
        var r = Assert.IsType<ProtectedExecutionResult.Executed>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Same(result, r.Execution);
        var done = Assert.IsType<OperationWorkflowResult.Completed>(r.Completion);
        Assert.Equal(result.Classification, done.Operation.CompletedAttempts[0].Result.Classification);
        Assert.Same(result, Assert.Single(rig.Completions).Result);
        Assert.Equal(CapabilityAuditOutcome.Executed, rig.Completions[0].Outcome);
        Assert.Equal(0, rig.TaskWrites);
    }

    [Fact]
    public async Task Success_with_audit_closed_domain_persisted_and_events_published_is_representable_and_audit_precedes_domain_completion()
    {
        var rig = Fresh();
        var r = Assert.IsType<ProtectedExecutionResult.Executed>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Equal(CapabilityAuditStatus.Closed, r.Audit);
        var done = Assert.IsType<OperationWorkflowResult.Completed>(r.Completion);
        Assert.IsType<EventPublicationResult.Published>(done.Publication);
        Assert.True(rig.Log.IndexOf("runtime") < rig.Log.IndexOf("auditCompletion"));
        Assert.True(rig.Log.IndexOf("auditCompletion") < rig.Log.IndexOf("saveOperation"));
        Assert.True(rig.Log.IndexOf("saveOperation") < rig.Log.IndexOf("publish"));
    }

    [Fact]
    public async Task Unknown_outcome_follows_the_mandatory_waiting_flow_with_an_atomic_commit()
    {
        var rig = Fresh();
        rig.RuntimeAnswer = Outcome(ExecutionResult.Classified(FailureClass.UnknownOutcome));
        var r = Assert.IsType<ProtectedExecutionResult.Executed>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        var done = Assert.IsType<OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation>(r.Completion);
        Assert.Same(TaskState.Waiting, done.Task.State);
        Assert.Same(WaitReason.OutcomeReconciliation, done.Task.WaitReason);
        Assert.True(done.Operation.HasUnresolvedUnknownOutcome);
        Assert.Single(rig.Commits);
        Assert.Empty(rig.OperationSaves);
        Assert.Equal(ExecEvidence, done.Facts.OfType<TaskStateChanged>().Single().Cause);
        Assert.Equal(CapabilityAuditStatus.Closed, r.Audit);
        Assert.Single(rig.RuntimeRequests);
    }

    // ---- crash / conflict recovery ----

    [Theory]
    [InlineData("taskConflict")]
    [InlineData("operationConflict")]
    [InlineData("unknownTaskConflict")]
    public async Task A_conflict_after_the_side_effect_never_calls_the_runtime_again_and_reports_pending_completion(string kind)
    {
        var rig = Fresh();
        if (kind == "unknownTaskConflict") rig.RuntimeAnswer = Outcome(ExecutionResult.Classified(FailureClass.UnknownOutcome));
        if (kind == "operationConflict") rig.CurrentOpToken = new OpToken(); else rig.CurrentTaskToken = new TaskToken();
        var r = Assert.IsType<ProtectedExecutionResult.ExecutedCompletionPending>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Single(rig.RuntimeRequests);
        Assert.True(r.Reason is OperationWorkflowResult.TaskRevisionConflict or OperationWorkflowResult.OperationConflict);
        Assert.Equal(1, rig.LoadOperationCalls);
        Assert.Equal(1, rig.Log.Count(e => e == "loadTask"));
        Assert.Equal(1, rig.OperationSaves.Count + rig.Commits.Count);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(CapabilityAuditStatus.Closed, r.Audit);
        Assert.NotNull(r.Execution);
        Assert.Equal(ExecEvidence, r.ExecutionEvidence);
    }

    [Fact]
    public async Task The_ordinary_completion_workflow_can_recover_the_same_attempt_later_through_the_result_port()
    {
        var rig = Fresh();
        rig.CurrentTaskToken = new TaskToken();
        Assert.IsType<ProtectedExecutionResult.ExecutedCompletionPending>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));

        // Later: the persistence is healthy again and the Runtime-held durable result is read back for the same attempt.
        rig.CurrentTaskToken = rig.LoadedTaskToken;
        rig.Recoverable = new OperationAttemptResult.Available(ExecutionResult.Success(), ExecEvidence);
        var recovered = Assert.IsType<OperationWorkflowResult.Completed>(await rig.Recovery().CompleteActiveAttemptAsync(new CompleteActiveOperationAttemptRequest(OpId, Actor, Principal)));
        Assert.Equal(Attempt, recovered.Operation.CompletedAttempts[0].Id);
        Assert.Single(rig.RuntimeRequests);
    }

    [Fact]
    public void Both_completion_workflows_delegate_to_the_one_shared_internal_coordinator()
    {
        var coordinator = typeof(OperationCompletionService).Assembly.GetType("Jarvis.Application.OperationWorkflows.OperationCompletionCoordinator");
        Assert.NotNull(coordinator);
        Assert.False(coordinator!.IsPublic);
        foreach (var service in new[] { typeof(OperationCompletionService), typeof(ProtectedCapabilityExecutionService) })
        {
            var fields = service.GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Where(f => f.FieldType == coordinator).ToArray();
            Assert.Single(fields);
        }

        Assert.Equal(1, typeof(OperationCompletionService).Assembly.GetTypes().Count(t => t.Name == "OperationCompletionCoordinator"));
    }

    // ---- event publication ----

    [Fact]
    public async Task Facts_are_published_only_after_persistence_with_separate_correlation_causation_actor_and_principal()
    {
        var corr = CorrelationId.Create("request-corr");
        var caus = CausationId.Create("request-caus");
        var rig = Fresh();
        await rig.Protected().ExecuteProtectedCapabilityAsync(Req() with { Correlation = corr, Causation = caus });
        Assert.NotEmpty(rig.Published);
        Assert.All(rig.Published, e =>
        {
            Assert.Equal(corr, e.Correlation);
            Assert.Equal(caus, e.Causation);
            Assert.Equal(Actor, e.Actor);
            Assert.Equal(Principal, e.InitiatingPrincipal);
        });
        Assert.True(rig.Log.IndexOf("saveOperation") < rig.Log.IndexOf("materialize"));
    }

    // ---- runtime fault / cancellation after invocation ----

    private static void Fault(Rig rig, bool cancel)
    {
        if (cancel) rig.RuntimeCancels = true; else rig.RuntimeThrows = true;
    }

    private static CancellationToken Cancelled()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel();
        return cts.Token;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_runtime_fault_or_cancellation_after_invocation_becomes_core_unknown_outcome(bool cancel)
    {
        var rig = Fresh();
        Fault(rig, cancel);
        var token = cancel ? Cancelled() : CancellationToken.None;
        var r = Assert.IsType<ProtectedExecutionResult.Executed>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req(), token));

        Assert.Same(FailureClass.UnknownOutcome, r.Execution.Classification);
        Assert.True(r.Execution.IsUnknownOutcome);
        Assert.Equal(ExecutionBasis.RuntimeFaultEffectUncertain, r.Basis);
        Assert.Null(r.ExecutionEvidence);

        // The exception did not escape; the attempt is concluded and the Operation is blocked until reconciled.
        var done = Assert.IsType<OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation>(r.Completion);
        Assert.Null(done.Operation.ActiveAttempt);
        Assert.Same(FailureClass.UnknownOutcome, done.Operation.CompletedAttempts[0].Result.Classification);
        Assert.True(done.Operation.HasUnresolvedUnknownOutcome);
        Assert.Contains(done.Facts, f => f is UnknownOutcomeRecorded);
        Assert.Single(rig.RuntimeRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_runtime_fault_moves_the_running_task_atomically_to_waiting_for_outcome_reconciliation(bool cancel)
    {
        var rig = Fresh();
        Fault(rig, cancel);
        var r = Assert.IsType<ProtectedExecutionResult.Executed>(
            await rig.Protected().ExecuteProtectedCapabilityAsync(Req(), cancel ? Cancelled() : CancellationToken.None));
        var done = Assert.IsType<OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation>(r.Completion);
        Assert.Same(TaskState.Waiting, done.Task.State);
        Assert.Same(WaitReason.OutcomeReconciliation, done.Task.WaitReason);
        Assert.Null(done.Task.ActiveAttempt);
        var commit = Assert.Single(rig.Commits);
        Assert.Same(rig.LoadedOpToken, commit.OpRevision);
        Assert.Same(rig.LoadedTaskToken, commit.TaskRevision);
        Assert.Empty(rig.OperationSaves);
        Assert.Equal(0, rig.TaskWrites);

        // No execution evidence was invented: the Task change carries no cause.
        Assert.Null(done.Facts.OfType<TaskStateChanged>().Single().Cause);
        Assert.Equal([typeof(OperationAttemptConcluded), typeof(UnknownOutcomeRecorded), typeof(ExecutionAttemptEnded), typeof(TaskStateChanged)],
            done.Facts.Select(f => f.GetType()).ToArray());
        Assert.IsType<EventPublicationResult.Published>(done.Publication);
        Assert.Equal(4, rig.Published.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_runtime_fault_never_calls_the_runtime_again_or_retries_the_side_effect(bool cancel)
    {
        var rig = Fresh();
        Fault(rig, cancel);
        await rig.Protected().ExecuteProtectedCapabilityAsync(Req(), cancel ? Cancelled() : CancellationToken.None);
        Assert.Single(rig.RuntimeRequests);
        Assert.Equal(1, rig.Log.Count(e => e == "runtime"));
        Assert.Equal(0, rig.AttemptIdsGenerated);
        Assert.Equal(1, rig.LoadOperationCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_runtime_fault_attempts_audit_completion_and_a_gap_if_completion_fails(bool cancel)
    {
        var closed = Fresh();
        Fault(closed, cancel);
        var a = Assert.IsType<ProtectedExecutionResult.Executed>(
            await closed.Protected().ExecuteProtectedCapabilityAsync(Req(), cancel ? Cancelled() : CancellationToken.None));
        var completion = Assert.Single(closed.Completions);
        Assert.Equal(CapabilityAuditOutcome.RuntimeFaultedEffectUncertain, completion.Outcome);
        Assert.Same(FailureClass.UnknownOutcome, completion.Result!.Classification);
        Assert.Null(completion.ExecutionEvidence);
        Assert.Equal(IntentRef, completion.Intent);
        Assert.Equal(CapabilityAuditStatus.Closed, a.Audit);
        Assert.Empty(closed.Gaps);

        var gap = Fresh();
        Fault(gap, cancel);
        gap.CompletionResult = new AuditRecordResult.Unavailable();
        var b = Assert.IsType<ProtectedExecutionResult.Executed>(
            await gap.Protected().ExecuteProtectedCapabilityAsync(Req(), cancel ? Cancelled() : CancellationToken.None));
        Assert.Equal(CapabilityAuditStatus.GapRecorded, b.Audit);
        Assert.Equal(IntentRef, Assert.Single(gap.Gaps).Intent);
        Assert.IsType<OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation>(b.Completion);

        var lost = Fresh();
        Fault(lost, cancel);
        lost.CompletionResult = new AuditRecordResult.Unavailable();
        lost.GapResult = new AuditRecordResult.Unavailable();
        var c = Assert.IsType<ProtectedExecutionResult.Executed>(
            await lost.Protected().ExecuteProtectedCapabilityAsync(Req(), cancel ? Cancelled() : CancellationToken.None));
        Assert.Equal(CapabilityAuditStatus.GapUnrecorded, c.Audit);
        Assert.IsType<OperationWorkflowResult.CompletedAwaitingOutcomeReconciliation>(c.Completion);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("operation")]
    public async Task A_conflict_after_a_runtime_fault_does_not_replay_the_runtime_and_exposes_pending_persistence(string conflict)
    {
        var rig = Fresh();
        rig.RuntimeThrows = true;
        if (conflict == "task") rig.CurrentTaskToken = new TaskToken(); else rig.CurrentOpToken = new OpToken();
        var r = Assert.IsType<ProtectedExecutionResult.ExecutedCompletionPending>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Same(FailureClass.UnknownOutcome, r.Execution.Classification);
        Assert.Equal(ExecutionBasis.RuntimeFaultEffectUncertain, r.Basis);
        Assert.Null(r.ExecutionEvidence);
        Assert.True(r.Reason is OperationWorkflowResult.TaskRevisionConflict or OperationWorkflowResult.OperationConflict);
        Assert.Single(rig.RuntimeRequests);
        Assert.Single(rig.Commits);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Equal(1, rig.LoadOperationCalls);
        Assert.Equal(CapabilityAuditStatus.Closed, r.Audit);
    }

    [Fact]
    public async Task A_non_running_task_never_reaches_the_runtime_so_no_fault_can_occur_there()
    {
        var paused = new Rig().With(
            new TaskSnapshot(Id, TaskState.Paused, null, null, null, [new EndedExecutionAttempt(ExecAttempt, AttemptTerminationReason.Paused)]), InFlight());
        paused.RuntimeThrows = true;
        Assert.IsType<ProtectedExecutionResult.TaskNotRunning>(await paused.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Empty(paused.RuntimeRequests);
    }

    [Fact]
    public async Task Unavailable_before_execution_stays_distinct_and_leaves_the_attempt_active()
    {
        var rig = Fresh();
        rig.RuntimeAnswer = new CapabilityExecutionResult.UnavailableBeforeExecution();
        var r = Assert.IsType<ProtectedExecutionResult.RuntimeUnavailableBeforeExecution>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req()));
        Assert.Empty(rig.OperationSaves);
        Assert.Empty(rig.Commits);
        Assert.Equal(0, rig.PublishCalls);
        Assert.Single(rig.RuntimeRequests);
        Assert.Equal(CapabilityAuditStatus.Closed, r.Audit);
    }

    [Fact]
    public async Task Cancellation_before_runtime_invocation_still_cancels_normally_and_closes_the_intent()
    {
        var rig = Fresh();
        rig.PolicyCancels = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Protected().ExecuteProtectedCapabilityAsync(Req(), Cancelled()));
        Assert.Empty(rig.RuntimeRequests);
        Assert.Empty(rig.OperationSaves);
        Assert.Empty(rig.Commits);
        Assert.Equal(CapabilityAuditOutcome.PolicyUnavailable, Assert.Single(rig.Completions).Outcome);
    }

    [Fact]
    public async Task Cancellation_after_a_runtime_outcome_does_not_lose_the_outcome()
    {
        var rig = Fresh();
        rig.RuntimeAnswer = Outcome(ExecutionResult.Success());
        var r = Assert.IsType<ProtectedExecutionResult.Executed>(await rig.Protected().ExecuteProtectedCapabilityAsync(Req(), Cancelled()));
        Assert.True(r.Execution.IsSuccess);
        Assert.Equal(ExecutionBasis.RuntimeOutcome, r.Basis);
        Assert.Single(rig.OperationSaves);
    }

    [Fact]
    public void Diagnostics_are_not_carried_into_results_or_audit_contracts()
    {
        var names = typeof(ProtectedExecutionResult).GetNestedTypes().SelectMany(t => t.GetProperties()).Select(p => p.PropertyType).ToArray();
        Assert.DoesNotContain(typeof(Exception), names);
        var audit = typeof(CapabilityAuditCompletion).GetProperties().Select(p => p.PropertyType).ToArray();
        Assert.DoesNotContain(typeof(Exception), audit);
        Assert.DoesNotContain(typeof(string), audit);
    }

    // ---- boundaries ----

    [Fact]
    public void The_workflow_adds_no_infrastructure_emergency_bypass_or_unprotected_path()
    {
        var ctor = typeof(ProtectedCapabilityExecutionService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToArray();
        Assert.Contains(typeof(ICapabilityRuntimePort), ctor);
        Assert.Contains(typeof(ICapabilityPolicyDecisionPort), ctor);
        Assert.Contains(typeof(ICapabilityAuditPort), ctor);
        Assert.DoesNotContain(typeof(IPolicyDecisionPort), ctor);
        Assert.DoesNotContain(typeof(IAuditPort), ctor);
        Assert.Equal(["ExecuteProtectedCapabilityAsync"],
            typeof(ProtectedCapabilityExecutionService).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).ToArray());
        Assert.DoesNotContain(typeof(ProtectedCapabilityExecutionService).Assembly.GetTypes(),
            t => t.IsClass && !t.IsAbstract && (typeof(ICapabilityRuntimePort).IsAssignableFrom(t) || typeof(ICapabilityPolicyDecisionPort).IsAssignableFrom(t) || typeof(ICapabilityAuditPort).IsAssignableFrom(t)));
        Assert.DoesNotContain(typeof(ProtectedCapabilityExecutionService).Assembly.GetTypes(),
            t => t.Name.Contains("Emergency") || t.Name.Contains("Unprotected") || t.Name.Contains("Lease"));
    }
}
