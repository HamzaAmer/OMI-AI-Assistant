using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

/// <summary>Lifecycle, Operation, Failure, Reconciliation and Contract modules working together, with no module owning another.</summary>
public sealed class CoreIntegrationTests
{
    private static readonly TaskId TaskIdentity = Fixtures.TaskIdentity;

    /// <summary>Drives a Task through real lifecycle decisions to RUNNING under the given Task Execution Attempt.</summary>
    private static TaskSnapshot RunningUnder(string attempt, TaskSnapshot? from = null)
    {
        var task = from ?? TaskLifecycle.Create(TaskIdentity, new Timestamp(1)).Task;
        if (ReferenceEquals(task.State, TaskState.Created))
        {
            task = Fixtures.AssertAccepted(Fixtures.Decide(task, TaskState.Ready, Fixtures.ValidContext(task, TaskState.Ready))).Result;
        }

        var context = Fixtures.ValidContext(task, TaskState.Running) with { NewExecutionAttemptId = Fixtures.Attempt(attempt) };
        return Fixtures.AssertAccepted(Fixtures.Decide(task, TaskState.Running, context)).Result;
    }

    private static TaskSnapshot Apply(TaskSnapshot task, TaskState to, Func<TransitionContext, TransitionContext>? adjust = null)
    {
        var context = Fixtures.ValidContext(task, to);
        return Fixtures.AssertAccepted(Fixtures.Decide(task, to, adjust is null ? context : adjust(context))).Result;
    }

    private static TaskSnapshot Registered(TaskSnapshot task, out Operation operation, string id = "op-1")
    {
        var registered = OpFx.AssertAccepted(OperationExecution.Register(task, new RegisterOperationContext { OperationId = OperationId.Create(id), RegisteredAt = new Timestamp(5) }));
        operation = registered.Result;
        return task;
    }

    // ---- both modules agree on the active Task Execution Attempt --------------------------------

    [Fact]
    public void The_lifecycle_and_the_operation_agree_on_the_active_task_execution_attempt()
    {
        var task = RunningUnder("exec-1");
        Registered(task, out var operation);

        var started = OpFx.Started(operation, "oa-1", "exec-1", task);
        Assert.Equal(task.ActiveAttempt, started.ActiveAttempt!.ExecutionAttemptId);
        Assert.Empty(OperationTaskConsistency.Validate(started, task));

        // The attempt it ran under is not the Task's active one once the Task begins a new attempt.
        var completed = OpFx.Completed(started, "oa-1", OpFx.Failed(FailureClass.TransientFailure));
        var ready = Apply(task, TaskState.Ready, c => Fixtures.ValidContext(task, TaskState.Ready, "runtimeInterruption") with { Timestamp = c.Timestamp });
        var second = RunningUnder("exec-2", ready);

        OpFx.AssertRejected(
            OpFx.Start(completed, second, OpFx.StartContext("oa-2", "exec-1").WithSafeRetry()),
            OperationViolationCategory.ExecutionAttemptMismatch);
        var continued = OpFx.Started(completed, "oa-2", "exec-2", second, safeRetry: true);

        Assert.Equal(second.ActiveAttempt, continued.ActiveAttempt!.ExecutionAttemptId);
        Assert.Equal(Fixtures.Attempt("exec-1"), continued.CompletedAttempts[0].ExecutionAttemptId);
        Assert.Empty(OperationTaskConsistency.Validate(continued, second));
    }

    [Fact]
    public void An_operation_cannot_run_against_a_task_that_belongs_to_another_task_identity()
    {
        var other = new TaskSnapshot(TaskId.Create("task-other"), TaskState.Running, null, Fixtures.Executor(), Fixtures.Attempt("attempt-2"), null);
        var operation = OpFx.Fresh();

        OpFx.AssertRejected(OpFx.Start(operation, other, OpFx.StartContext("oa-1")), OperationViolationCategory.TaskPreconditionNotMet, "task.mismatch");
        Assert.Equal(
            "operation.task.mismatch",
            Assert.Single(OperationTaskConsistency.Validate(operation, other)).Rule);
        Assert.Null(OperationTaskConsistency.OutstandingRequirement(
            OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.UnknownOutcome)), other));

        // Registering creates the Operation for the Task it was registered against, never another.
        var registered = OpFx.AssertAccepted(OperationExecution.Register(other, new RegisterOperationContext { OperationId = OperationId.Create("x"), RegisteredAt = new Timestamp(1) }));
        Assert.Equal(other.Id, registered.Result.TaskId);
        Assert.NotEqual(operation.TaskId, registered.Result.TaskId);
    }

    [Fact]
    public void An_operation_attempt_must_have_run_under_an_execution_attempt_the_task_actually_had()
    {
        var task = RunningUnder("exec-1");
        Registered(task, out var operation);
        var started = OpFx.Started(operation, "oa-1", "exec-1", task);

        // The same Operation against a Task that never had exec-1 is a contradiction.
        var stranger = OpFx.RunningTask("exec-77");
        var violations = OperationTaskConsistency.Validate(started, stranger);
        Assert.Equal("operation.attempt.executionAttempt.unknownToTask", Assert.Single(violations).Rule);
        Assert.Equal(OperationViolationCategory.InconsistentTaskOperation, violations[0].Category);

        // After the Task ended exec-1 the attempt may still be in flight; that is consistent.
        var later = RunningUnder("exec-2", Apply(task, TaskState.Ready, _ => Fixtures.ValidContext(task, TaskState.Ready, "runtimeInterruption")));
        Assert.Empty(OperationTaskConsistency.Validate(started, later));
    }

    // ---- the Unknown Outcome requirement and the lifecycle -----------------------------------

    [Fact]
    public void The_unknown_outcome_requirement_is_only_ever_the_canonical_running_to_waiting_outcome_reconciliation()
    {
        var requirements = new HashSet<RequiredTaskTransition>();

        foreach (var (_, active) in new[] { ("a", OpFx.Started(OpFx.Fresh(), "oa-1")), ("b", OpFx.Started(OpFx.Fresh("op-2"), "oa-9")) })
        {
            foreach (var failureClass in FailureClass.All)
            {
                var accepted = OpFx.AssertAccepted(OpFx.Complete(active, OpFx.CompleteContext(active.ActiveAttempt!.Id.Value, OpFx.Failed(failureClass))));
                if (accepted.RequiredTaskTransition is not null)
                {
                    requirements.Add(accepted.RequiredTaskTransition);
                    Assert.True(accepted.Result.HasUnresolvedUnknownOutcome);
                }
            }
        }

        var only = Assert.Single(requirements);
        Assert.Contains(TaskLifecycle.CanonicalTransitions, t => ReferenceEquals(t.From, only.From) && ReferenceEquals(t.To, only.To));
        Assert.Same(TaskState.Running, only.From);
        Assert.Same(TaskState.Waiting, only.To);
        Assert.True(only.WaitReason.IsOutcomeReconciliation);
    }

    [Theory]
    [InlineData("CONFIRMED_PREVIOUS_SUCCESS", "SUCCEEDED")]
    [InlineData("SAFE_FURTHER_EXECUTION", "READY")]
    [InlineData("TERMINAL_UNRECOVERABLE_RESULT", "FAILED")]
    public void One_reconciliation_disposition_resolves_both_the_operation_and_the_waiting_task_consistently(string dispositionName, string taskTargetName)
    {
        var disposition = ReconciliationDisposition.All.Single(d => d.Name == dispositionName);
        var taskTarget = Fixtures.State(taskTargetName);

        // RUNNING Task with an Operation in flight; the attempt comes back Unknown.
        var running = RunningUnder("exec-1");
        Registered(running, out var operation);
        var inFlight = OpFx.Started(operation, "oa-1", "exec-1", running);
        var unknown = OpFx.AssertAccepted(OpFx.Complete(inFlight, OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome))));

        // The mandatory requirement is outstanding while the Task is still RUNNING; the application applies it.
        var required = OperationTaskConsistency.OutstandingRequirement(unknown.Result, running);
        Assert.Equal(unknown.RequiredTaskTransition, required);
        var waiting = Apply(running, required!.To, c => c with { WaitReason = required.WaitReason });
        Assert.True(waiting.WaitReason!.IsOutcomeReconciliation);
        Assert.Null(OperationTaskConsistency.OutstandingRequirement(unknown.Result, waiting));

        // The same disposition evidence reconciles the Operation and lets the Task leave WAITING.
        var evidence = new ReconciliationDispositionEvidence(disposition, Fixtures.Evidence("reconciliation"));
        var reconciled = OpFx.AssertAccepted(OperationExecution.RecordReconciliation(
            unknown.Result, new ReconcileContext { Disposition = evidence, ReconciledAt = new Timestamp(9) })).Result;
        var context = Fixtures.ValidContext(waiting, taskTarget) with { ReconciliationDisposition = evidence };
        var after = Fixtures.AssertAccepted(Fixtures.Decide(waiting, taskTarget, context)).Result;

        Assert.Same(taskTarget, after.State);
        Assert.False(reconciled.HasUnresolvedUnknownOutcome);
        Assert.Equal(disposition.Name == "CONFIRMED_PREVIOUS_SUCCESS", reconciled.IsSucceeded);
        Assert.Equal(disposition.Name == "TERMINAL_UNRECOVERABLE_RESULT", reconciled.IsTerminallyFailed);
        Assert.Equal(disposition.Name == "SAFE_FURTHER_EXECUTION", reconciled.IsSafeToRetryAfterReconciliation);

        // A disposition for a different outcome would not have released the Task.
        var wrong = ReconciliationDisposition.All.First(d => d.IsResolving && !ReferenceEquals(d, disposition));
        Fixtures.AssertRejected(
            Fixtures.Decide(waiting, taskTarget, context with { ReconciliationDisposition = new ReconciliationDispositionEvidence(wrong, Fixtures.Evidence("wrong")) }),
            ViolationCategory.ReconciliationRestriction);

        if (disposition.Name == "SAFE_FURTHER_EXECUTION")
        {
            // Task READY -> RUNNING under a fresh attempt; the Operation continues without further evidence.
            var again = RunningUnder("exec-2", after);
            var retried = OpFx.Started(reconciled, "oa-2", "exec-2", again);
            Assert.Equal(operation.Id, retried.Id);
            Assert.Empty(OperationTaskConsistency.Validate(retried, again));
        }
        else
        {
            OpFx.AssertRejected(OpFx.Start(reconciled, running, OpFx.StartContext("oa-2", "exec-1")), OperationViolationCategory.OperationClosed);
        }
    }

    [Fact]
    public void An_outstanding_requirement_exists_only_for_an_unresolved_unknown_outcome_on_a_running_task()
    {
        var task = OpFx.RunningTask();
        var unknown = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.UnknownOutcome));

        Assert.Equal(
            new RequiredTaskTransition(TaskState.Running, TaskState.Waiting, WaitReason.OutcomeReconciliation),
            OperationTaskConsistency.OutstandingRequirement(unknown, task));

        // No unknown outcome, a resolved one, or a Task that is not RUNNING: nothing outstanding.
        Assert.Null(OperationTaskConsistency.OutstandingRequirement(OpFx.AfterFirstAttempt(OpFx.Success()), task));
        Assert.Null(OperationTaskConsistency.OutstandingRequirement(OpFx.Fresh(), task));
        Assert.Null(OperationTaskConsistency.OutstandingRequirement(OpFx.Reconciled(unknown, ReconciliationDisposition.SafeFurtherExecution), task));
        foreach (var state in TaskState.All.Where(state => !ReferenceEquals(state, TaskState.Running)))
        {
            Assert.Null(OperationTaskConsistency.OutstandingRequirement(unknown, Fixtures.Snapshot(state)));
        }
    }

    // ---- failure classification, terminal dominance, identities ---------------------------------

    [Fact]
    public void A_failure_classification_alone_never_mutates_the_task_whatever_the_operation_concluded()
    {
        foreach (var failureClass in FailureClass.All)
        {
            var task = RunningUnder("exec-1");
            var before = task with { };
            Registered(task, out var operation);
            var started = OpFx.Started(operation, "oa-1", "exec-1", task);

            var accepted = OpFx.AssertAccepted(OpFx.Complete(started, OpFx.CompleteContext("oa-1", OpFx.Failed(failureClass))));

            Assert.Equal(before, task);
            Assert.Same(TaskState.Running, task.State);
            Assert.Equal(ReferenceEquals(failureClass, FailureClass.UnknownOutcome), accepted.RequiresOutcomeReconciliation);

            // The lifecycle is exactly as free as before: the same transitions are accepted or refused.
            foreach (var transition in TaskLifecycle.CanonicalTransitions.Where(t => ReferenceEquals(t.From, TaskState.Running)))
            {
                Assert.IsType<TransitionAccepted>(Fixtures.Decide(task, transition.To, Fixtures.ValidContext(task, transition.To)));
            }
        }
    }

    [Fact]
    public void A_terminal_task_stays_terminal_whatever_the_operations_report()
    {
        var task = RunningUnder("exec-1");
        Registered(task, out var operation);
        var inFlight = OpFx.Started(operation, "oa-1", "exec-1", task);

        // The Task is cancelled while the attempt is still in flight.
        var cancelled = Apply(task, TaskState.Cancelled);
        Assert.True(cancelled.State.IsTerminal);

        // Operation rules still hold: the late result is accepted, but the Task is no place to start or register anything.
        var unknown = OpFx.AssertAccepted(OpFx.Complete(inFlight, OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome))));
        Assert.True(unknown.RequiresOutcomeReconciliation);
        OpFx.AssertRejected(OpFx.Start(OpFx.Fresh("op-2"), cancelled, OpFx.StartContext("oa-1", "exec-1")), OperationViolationCategory.TaskPreconditionNotMet, "task.notRunning");
        OpFx.AssertRejected(
            OperationExecution.Register(cancelled, new RegisterOperationContext { OperationId = OperationId.Create("op-3"), RegisteredAt = new Timestamp(1) }),
            OperationViolationCategory.TaskPreconditionNotMet,
            "task.notRunning");

        // The obligation cannot revive the Task: the lifecycle refuses it, and nothing is outstanding on a terminal Task.
        var required = unknown.RequiredTaskTransition!;
        Fixtures.AssertRejected(
            Fixtures.Decide(cancelled, required.To, Fixtures.ValidContext(task, required.To) with { WaitReason = required.WaitReason }),
            ViolationCategory.TerminalSource);
        Assert.Null(OperationTaskConsistency.OutstandingRequirement(unknown.Result, cancelled));
        Assert.Same(TaskState.Cancelled, cancelled.State);
    }

    [Fact]
    public void Contract_identities_and_execution_identities_cannot_be_confused()
    {
        Type[] executionIdentities =
            [typeof(ExecutionAttemptId), typeof(OperationAttemptId), typeof(ExecutorReference)];
        Type[] contractIdentities =
            [typeof(MessageId), typeof(CorrelationId), typeof(CausationId), typeof(ContractType), typeof(ContractVersion), typeof(PayloadReference)];

        // The envelope carries Task and Operation identities and contract-side identities, never an attempt identity.
        var envelopeTypes = typeof(ContractEnvelope).GetProperties().Select(property => Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType).ToList();
        Assert.All(executionIdentities, type => Assert.DoesNotContain(type, envelopeTypes));

        // The execution side carries no contract-side identity.
        var executionMembers = new[] { typeof(ActiveOperationAttempt), typeof(CompletedOperationAttempt), typeof(EndedExecutionAttempt), typeof(StartAttemptContext), typeof(CompleteAttemptContext) }
            .SelectMany(type => type.GetProperties().Select(property => property.PropertyType));
        Assert.All(contractIdentities, type => Assert.DoesNotContain(type, executionMembers));

        // And no value of one kind equals a value of the other, even with identical text.
        foreach (var execution in executionIdentities)
        {
            foreach (var contract in contractIdentities)
            {
                var left = execution.GetMethod("Create")!.Invoke(null, ["same"])!;
                var right = contract.GetMethod("Create")!.Invoke(null, ["same"])!;
                Assert.False(left.Equals(right), $"{execution.Name} equals {contract.Name}");
            }
        }
    }

    [Fact]
    public void Facts_wrapped_for_a_contract_keep_correlation_and_causation_distinct_from_execution_identities()
    {
        var task = RunningUnder("exec-1");
        Registered(task, out var operation);
        var started = OpFx.AssertAccepted(OpFx.Start(operation, task, OpFx.StartContext("oa-1", "exec-1")));
        var fact = Assert.IsType<OperationAttemptStarted>(Assert.Single(started.Facts));

        // The application layer builds the envelope; the Task and Operation identities come straight from the fact.
        var envelope = new ContractEnvelope(
            ContractType.Create("operation.attempt.started"), ContractVersion.Create("v1"), MessageId.Create("message-1"), fact.OccurredAt,
            ActorIdentity.ForService(ServiceId.Create("task-service")), null, fact.TaskId, fact.OperationId,
            CorrelationId.Create("correlation-1"), CausationId.Create("cause-1"), EnvironmentReference.Create("DEMO"),
            EnvelopePayload.ReferenceTo(PayloadReference.Create("payload-1")));

        var accepted = Assert.IsType<EnvelopeAccepted>(ContractValidator.Validate(envelope, [new ContractDefinition(envelope.ContractType!, envelope.ContractVersion!, RequiresTask: true, RequiresOperation: true)]));
        Assert.Equal(task.Id, accepted.Envelope.Task);
        Assert.Equal(operation.Id, accepted.Envelope.Operation);
        Assert.NotEqual<object>(accepted.Envelope.Correlation!, accepted.Envelope.Causation!);
    }

    // ---- no module performs I/O or calls a platform service -------------------------------------

    [Fact]
    public void No_core_member_uses_io_network_threading_or_process_types()
    {
        string[] forbiddenNamespaces = ["System.IO", "System.Net", "System.Threading", "System.Diagnostics", "System.Data", "System.Text.Json", "System.Reflection"];
        var assembly = typeof(CoreFact).Assembly;

        var used = assembly.GetExportedTypes()
            .SelectMany(Fixtures.MemberTypes)
            .Select(type => type.Namespace ?? string.Empty)
            .Distinct()
            .ToList();

        Assert.All(used, ns => Assert.DoesNotContain(forbiddenNamespaces, forbidden => ns.StartsWith(forbidden, StringComparison.Ordinal)));
        Assert.DoesNotContain(
            assembly.GetExportedTypes().SelectMany(type => type.GetMethods()).Where(method => !method.IsSpecialName),
            method => method.ReturnType == typeof(System.Threading.Tasks.Task)
                      || method.ReturnType == typeof(System.Threading.Tasks.ValueTask)
                      || (method.ReturnType.IsGenericType
                          && (method.ReturnType.GetGenericTypeDefinition() == typeof(System.Threading.Tasks.Task<>)
                              || method.ReturnType.GetGenericTypeDefinition() == typeof(System.Threading.Tasks.ValueTask<>))));
    }

    // ---- an integrated walk across Task and Operation ------------------------------------------

    [Fact]
    public void A_long_seeded_walk_across_task_and_operation_never_breaks_a_cross_module_invariant()
    {
        var random = new Random(20261011);
        var created = TaskLifecycle.Create(TaskIdentity, new Timestamp(1));
        var task = created.Task;
        Operation? operation = null;
        var counter = 0;
        var accepted = 0;
        var facts = 0;
        var obligationsApplied = 0;
        var obligationsSeen = 0;
        var unknownCompletions = 0;

        for (var step = 0; step < 12000; step++)
        {
            var before = task with { };

            // A closed Operation takes no more attempts; the next logical intent is a new Operation.
            if (operation is not null && (operation.IsSucceeded || operation.IsTerminallyFailed))
            {
                operation = null;
            }

            // Occasional Task transitions, mostly Operation steps, so Operations see unknown outcomes while the Task is still RUNNING.
            var pick = random.Next(12);
            var action = pick == 0 ? 0 : pick == 1 ? 2 : pick < 4 ? 3 : pick < 9 ? 4 : 5;
            switch (action)
            {
                case 0:
                    // A Task transition the lifecycle accepts (through the oracle context), sometimes applying the Unknown Outcome obligation.
                    var options = TaskLifecycle.CanonicalTransitions.Where(t => ReferenceEquals(t.From, task.State)).ToList();
                    if (options.Count == 0)
                    {
                        // A terminal Task never returns; the walk continues with a different Task and no Operation.
                        task = TaskLifecycle.Create(TaskId.Create($"task-w{++counter}"), new Timestamp(counter)).Task;
                        operation = null;
                        break;
                    }

                    // Mostly stay alive, so Operations get to run; sometimes end the Task.
                    var alive = options.Where(option => !option.To.IsTerminal).ToList();
                    var pool = alive.Count > 0 && random.Next(10) != 0 ? alive : options;
                    var next = pool[random.Next(pool.Count)].To;
                    var context = Fixtures.ValidContext(task, next) with { NewExecutionAttemptId = Fixtures.Attempt($"w-{++counter}") };
                    if (random.Next(3) == 0 && context.WaitReason is not null)
                    {
                        context = context with { WaitReason = WaitReason.Known[random.Next(WaitReason.Known.Count)] };
                    }

                    var decided = TaskLifecycle.Decide(task, next, context);
                    if (decided is TransitionAccepted ok)
                    {
                        Assert.NotEmpty(ok.Facts);
                        facts += ok.Facts.Length;
                        task = ok.Result;
                        accepted++;
                    }

                    break;

                case 2 when operation is null:
                    if (OperationExecution.Register(task, new RegisterOperationContext { OperationId = OperationId.Create($"o-{++counter}"), RegisteredAt = new Timestamp(counter) }) is OperationAccepted registered)
                    {
                        operation = registered.Result;
                        facts += registered.Facts.Length;
                        accepted++;
                    }

                    break;

                case 3 when operation is not null && task.ActiveAttempt is not null:
                    var start = OpFx.StartContext($"p-{++counter}", task.ActiveAttempt.Value).WithSafeRetry().WithPolicyEligibility();
                    if (OperationExecution.StartAttempt(operation, task, start) is OperationAccepted started)
                    {
                        operation = started.Result;
                        facts += started.Facts.Length;
                        accepted++;
                    }

                    break;

                case 4 when operation?.ActiveAttempt is not null:
                    var failureClass = random.Next(5) == 0 ? null : FailureClass.All[random.Next(FailureClass.All.Count)];
                    var result = failureClass is null ? OpFx.Success() : OpFx.Failed(failureClass);
                    if (OperationExecution.CompleteAttempt(operation, OpFx.CompleteContext(operation.ActiveAttempt.Id.Value, result)) is OperationAccepted completed)
                    {
                        Assert.Equal(result.IsUnknownOutcome, completed.RequiresOutcomeReconciliation);
                        unknownCompletions += completed.RequiresOutcomeReconciliation ? 1 : 0;
                        operation = completed.Result;
                        facts += completed.Facts.Length;
                        accepted++;
                    }

                    break;

                case 5 when operation is not null:
                    var disposition = ReconciliationDisposition.All[random.Next(ReconciliationDisposition.All.Count)];
                    if (OperationExecution.RecordReconciliation(operation, OpFx.ReconcileContext(disposition)) is OperationAccepted reconciled)
                    {
                        operation = reconciled.Result;
                        facts += reconciled.Facts.Length;
                        accepted++;
                    }

                    break;
            }

            // Only lifecycle decisions move the Task, and a terminal Task never changes.
            Assert.Empty(task.Validate());
            if (before.State.IsTerminal && before.Id.Equals(task.Id))
            {
                Assert.Same(before.State, task.State);
            }

            if (operation is not null)
            {
                Assert.Empty(operation.Validate());
                Assert.Empty(OperationTaskConsistency.Validate(operation, task));

                // The mandatory obligation: whenever it is outstanding, the lifecycle accepts the required transition.
                if (OperationTaskConsistency.OutstandingRequirement(operation, task) is { } outstanding)
                {
                    obligationsSeen++;
                    if (random.Next(2) == 0)
                    {
                        var context = Fixtures.ValidContext(task, outstanding.To) with { WaitReason = outstanding.WaitReason };
                        var applied = Assert.IsType<TransitionAccepted>(TaskLifecycle.Decide(task, outstanding.To, context));
                        Assert.True(applied.Result.WaitReason!.IsOutcomeReconciliation);
                        Assert.Null(OperationTaskConsistency.OutstandingRequirement(operation, applied.Result));
                        task = applied.Result;
                        obligationsApplied++;
                    }
                }
            }
        }

        Assert.True(accepted > 500, $"accepted only {accepted}");
        Assert.True(facts > 500, $"produced only {facts} facts");
        Assert.True(unknownCompletions > 20, $"only {unknownCompletions} unknown completions");
        Assert.True(obligationsSeen > 20, $"saw the obligation only {obligationsSeen} times (unknown completions: {unknownCompletions})");
        Assert.True(obligationsApplied > 10, $"applied the obligation only {obligationsApplied} times");
    }
}