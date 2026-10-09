using System.Reflection;
using Jarvis.Core.Facts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

/// <summary>The Core-owned domain facts named by the frozen design: produced by accepted decisions, never published.</summary>
public sealed class CoreFactsTests
{
    private static readonly string[] FrozenFactNames =
    [
        // Task: created; state changed; attempt started / ended; handoff recorded; control action accepted.
        nameof(TaskCreated), nameof(TaskStateChanged), nameof(ExecutionAttemptStarted), nameof(ExecutionAttemptEnded),
        nameof(ExecutorHandoffRecorded), nameof(ControlActionAccepted),
        // Operation: registered; attempt started / concluded; unknown outcome and reconciliation recorded.
        nameof(OperationRegistered), nameof(OperationAttemptStarted), nameof(OperationAttemptConcluded),
        nameof(UnknownOutcomeRecorded), nameof(OutcomeReconciliationRecorded),
    ];

    private static IEnumerable<Type> FactTypes() =>
        typeof(CoreFact).Assembly.GetExportedTypes().Where(type => typeof(CoreFact).IsAssignableFrom(type) && type != typeof(CoreFact));

    private static string[] Names(IEnumerable<CoreFact> facts) => [.. facts.Select(fact => fact.GetType().Name)];

    // ---- the fact vocabulary ------------------------------------------------------------------

    [Fact]
    public void The_fact_types_are_exactly_the_frozen_list()
    {
        Assert.Equal(11, FrozenFactNames.Length);
        Assert.Equal(FrozenFactNames.Order(StringComparer.Ordinal), FactTypes().Select(type => type.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Facts_are_immutable_unforgeable_values_without_identity_serialization_or_transport()
    {
        foreach (var type in FactTypes().Append(typeof(CoreFact)))
        {
            Assert.Empty(type.GetConstructors());
            Assert.All(type.GetProperties(), property => Assert.Null(property.SetMethod));
            Assert.All(type.GetProperties(), property =>
            {
                // A fact has no identity of its own (the envelope supplies one) and no payload or transport detail.
                Assert.NotEqual(typeof(EventId), property.PropertyType);
                Assert.NotEqual(typeof(MessageId), property.PropertyType);
                Assert.NotEqual(typeof(string), property.PropertyType);
            });
        }

        Assert.All(FactTypes(), type => Assert.True(type.IsSealed));
    }

    [Fact]
    public void Every_fact_names_its_task_and_the_time_it_was_given()
    {
        Assert.All(FactTypes(), type =>
        {
            Assert.NotNull(type.GetProperty(nameof(CoreFact.TaskId)));
            Assert.NotNull(type.GetProperty(nameof(CoreFact.OccurredAt)));
        });
    }

    // ---- Task creation ------------------------------------------------------------------------

    [Fact]
    public void Creating_a_task_yields_a_created_task_and_the_task_created_fact()
    {
        var created = TaskLifecycle.Create(TaskId.Create("task-new"), new Timestamp(42));

        Assert.Same(TaskState.Created, created.Task.State);
        Assert.Equal(TaskId.Create("task-new"), created.Task.Id);
        Assert.Empty(created.Task.Validate());
        Assert.Equal(TaskId.Create("task-new"), created.Fact.TaskId);
        Assert.Equal(new Timestamp(42), created.Fact.OccurredAt);
        Assert.Equal([created.Fact], created.Facts.ToArray());
        Assert.Throws<ArgumentNullException>(() => TaskLifecycle.Create(null!, new Timestamp(1)));
        Assert.Equal(created, TaskLifecycle.Create(TaskId.Create("task-new"), new Timestamp(42)));
    }

    // ---- facts of every accepted transition -----------------------------------------------------

    private static string[] ExpectedFactNames(string from, string to, string variant)
    {
        var names = new List<string>();
        if (from == "RUNNING")
        {
            names.Add(nameof(ExecutionAttemptEnded));
            if (variant == "handoff")
            {
                names.Add(nameof(ExecutorHandoffRecorded));
            }
        }

        names.Add(nameof(TaskStateChanged));
        if (to == "RUNNING")
        {
            names.Add(nameof(ExecutionAttemptStarted));
        }

        if (to == "PAUSED" || to == "CANCELLED" || (from == "PAUSED" && to == "READY"))
        {
            names.Add(nameof(ControlActionAccepted));
        }

        return [.. names];
    }

    [Theory]
    [MemberData(nameof(TransitionContextTests.CanonicalVariants), MemberType = typeof(TransitionContextTests))]
    public void Every_accepted_transition_produces_exactly_its_facts_in_a_fixed_order(string fromName, string toName, string variant)
    {
        var from = Fixtures.State(fromName);
        var to = Fixtures.State(toName);
        var snapshot = variant == "outcomeReconciliation" ? Fixtures.Snapshot(from, WaitReason.OutcomeReconciliation) : Fixtures.Snapshot(from);
        var context = Fixtures.ValidContext(snapshot, to, variant) with { Timestamp = new Timestamp(777) };

        var accepted = Fixtures.AssertAccepted(Fixtures.Decide(snapshot, to, context));

        Assert.Equal(ExpectedFactNames(fromName, toName, variant), Names(accepted.Facts));
        Assert.All(accepted.Facts, fact =>
        {
            Assert.Equal(snapshot.Id, fact.TaskId);
            Assert.Equal(new Timestamp(777), fact.OccurredAt);
        });
    }

    [Fact]
    public void The_state_change_fact_carries_from_to_wait_reason_and_cause()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var toWaiting = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Waiting,
            Fixtures.ValidContext(running, TaskState.Waiting) with { WaitReason = WaitReason.Create("VENDOR_HOLD") }));
        var changed = Assert.Single(toWaiting.Facts.OfType<TaskStateChanged>());
        Assert.Same(TaskState.Running, changed.From);
        Assert.Same(TaskState.Waiting, changed.To);
        Assert.Equal(WaitReason.Create("VENDOR_HOLD"), changed.WaitReason);
        Assert.Null(changed.Cause);

        var toFailed = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Failed,
            Fixtures.ValidContext(running, TaskState.Failed) with { Cause = Fixtures.Evidence("why-it-failed") }));
        var failed = Assert.Single(toFailed.Facts.OfType<TaskStateChanged>());
        Assert.Null(failed.WaitReason);
        Assert.Equal(Fixtures.Evidence("why-it-failed"), failed.Cause);
    }

    [Fact]
    public void Attempt_facts_carry_the_attempt_the_executor_and_the_termination_reason()
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        var started = Fixtures.AssertAccepted(Fixtures.Decide(ready, TaskState.Running, Fixtures.ValidContext(ready, TaskState.Running)));
        var startedFact = Assert.Single(started.Facts.OfType<ExecutionAttemptStarted>());
        Assert.Equal(Fixtures.Attempt("attempt-3"), startedFact.AttemptId);
        Assert.Equal(Fixtures.Executor("executor-2"), startedFact.Executor);

        var running = Fixtures.Snapshot(TaskState.Running);
        var ended = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Succeeded, Fixtures.ValidContext(running, TaskState.Succeeded)));
        var endedFact = Assert.Single(ended.Facts.OfType<ExecutionAttemptEnded>());
        Assert.Equal(running.ActiveAttempt, endedFact.AttemptId);
        Assert.Same(AttemptTerminationReason.Completed, endedFact.Termination);
    }

    [Fact]
    public void A_handoff_is_recorded_only_when_the_attempt_ended_by_handoff()
    {
        var running = Fixtures.Snapshot(TaskState.Running);

        var handoff = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Ready, Fixtures.ValidContext(running, TaskState.Ready, "handoff")));
        var recorded = Assert.Single(handoff.Facts.OfType<ExecutorHandoffRecorded>());
        Assert.Equal(running.ActiveAttempt, recorded.EndedAttemptId);
        Assert.Equal(Fixtures.Evidence("handoff-record"), recorded.HandoffRecord);

        foreach (var variant in new[] { "default", "runtimeInterruption" })
        {
            var other = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Ready, Fixtures.ValidContext(running, TaskState.Ready, variant)));
            Assert.Empty(other.Facts.OfType<ExecutorHandoffRecorded>());
        }
    }

    [Fact]
    public void A_control_action_fact_is_produced_for_pause_resume_and_cancel_only()
    {
        var expected = new Dictionary<(string, string), ControlCommand>();
        foreach (var transition in TaskLifecycle.CanonicalTransitions)
        {
            var command = TaskLifecycle.ControlCommandFor(transition.From, transition.To);
            var snapshot = Fixtures.Snapshot(transition.From);
            var accepted = Fixtures.AssertAccepted(Fixtures.Decide(snapshot, transition.To, Fixtures.ValidContext(snapshot, transition.To)));
            var actions = accepted.Facts.OfType<ControlActionAccepted>().ToList();

            if (command is null)
            {
                Assert.Empty(actions);
            }
            else
            {
                Assert.Equal(command.Value, Assert.Single(actions).Command);
                expected[(transition.From.Name, transition.To.Name)] = command.Value;
            }
        }

        Assert.Equal(9, expected.Count);
        Assert.Equal(3, expected.Count(pair => pair.Value == ControlCommand.Pause));
        Assert.Single(expected, pair => pair.Value == ControlCommand.Resume);
        Assert.Equal(5, expected.Count(pair => pair.Value == ControlCommand.Cancel));
    }

    [Fact]
    public void Refused_decisions_produce_no_facts_and_facts_are_deterministic_values()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var refused = Fixtures.Decide(running, TaskState.Paused, TransitionContext.Empty);

        Assert.IsType<TransitionRejected>(refused);
        Assert.DoesNotContain(typeof(TransitionRejected).GetProperties(), property => property.Name == "Facts");

        var context = Fixtures.ValidContext(running, TaskState.Waiting);
        var first = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Waiting, context));
        var second = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Waiting, context));
        Assert.Equal(first.Facts.ToArray(), second.Facts.ToArray());
        Assert.Equal(first, second);
    }

    [Fact]
    public void Ended_attempts_keep_the_reason_they_ended_and_it_matches_the_fact()
    {
        var running = Fixtures.Snapshot(TaskState.Running);

        foreach (var transition in TaskLifecycle.CanonicalTransitions.Where(t => ReferenceEquals(t.From, TaskState.Running)))
        {
            var context = Fixtures.ValidContext(running, transition.To);
            var accepted = Fixtures.AssertAccepted(Fixtures.Decide(running, transition.To, context));
            var last = accepted.Result.EndedAttempts[^1];

            Assert.Equal(running.ActiveAttempt, last.Id);
            Assert.Same(context.AttemptTermination, last.Termination);
            Assert.Same(last.Termination, accepted.Facts.OfType<ExecutionAttemptEnded>().Single().Termination);
        }
    }

    [Fact]
    public void A_stored_task_with_a_forged_termination_reason_is_inconsistent()
    {
        var forged = new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Ready, null, null, null,
            [new EndedExecutionAttempt(Fixtures.Attempt("a-1"), Fixtures.Forge<AttemptTerminationReason>())]);

        Assert.Contains(forged.Validate(), violation => violation.Rule == "attempts.ended.termination.undefined");
        Fixtures.AssertRejected(Fixtures.Decide(forged, TaskState.Cancelled, Fixtures.RichContext()), ViolationCategory.InconsistentInputState);
    }

    // ---- Operation facts ------------------------------------------------------------------------

    private static RegisterOperationContext RegisterContext(string id = "op-1", long at = 50) =>
        new() { OperationId = OperationId.Create(id), RegisteredAt = new Timestamp(at) };

    [Fact]
    public void Registering_an_operation_needs_a_running_task_and_yields_the_registered_fact()
    {
        var task = OpFx.RunningTask();
        var before = task with { };

        var decision = OperationExecution.Register(task, RegisterContext("op-9", 60));
        var accepted = OpFx.AssertAccepted(decision);

        Assert.Equal(before, task);
        Assert.Equal(OperationChange.OperationRegistered, accepted.Change);
        Assert.Equal(new Timestamp(60), accepted.OccurredAt);
        Assert.Equal(task.Id, accepted.Result.TaskId);
        Assert.Equal(OperationId.Create("op-9"), accepted.Result.Id);
        Assert.Empty(accepted.Result.CompletedAttempts);
        Assert.Null(accepted.Result.ActiveAttempt);

        var fact = Assert.IsType<OperationRegistered>(Assert.Single(accepted.Facts));
        Assert.Equal(OperationId.Create("op-9"), fact.OperationId);
        Assert.Equal(task.Id, fact.TaskId);
        Assert.Equal(new Timestamp(60), fact.OccurredAt);
    }

    [Fact]
    public void Registering_is_refused_unless_the_task_is_running_and_the_context_is_complete()
    {
        foreach (var state in TaskState.All.Where(state => !ReferenceEquals(state, TaskState.Running)))
        {
            OpFx.AssertRejected(
                OperationExecution.Register(Fixtures.Snapshot(state), RegisterContext()),
                OperationViolationCategory.TaskPreconditionNotMet,
                "task.notRunning");
        }

        OpFx.AssertRejected(
            OperationExecution.Register(new TaskSnapshot(Fixtures.TaskIdentity, TaskState.Running, null, null, null, null), RegisterContext()),
            OperationViolationCategory.TaskPreconditionNotMet,
            "task.inconsistent");
        OpFx.AssertRejected(OperationExecution.Register(OpFx.RunningTask(), new RegisterOperationContext { RegisteredAt = new Timestamp(1) }),
            OperationViolationCategory.MissingOrMalformedContext, "context.operationId.missing");
        OpFx.AssertRejected(OperationExecution.Register(OpFx.RunningTask(), new RegisterOperationContext { OperationId = OperationId.Create("x") }),
            OperationViolationCategory.MissingOrMalformedContext, "context.registeredAt.missing");
        OpFx.AssertRejected(OperationExecution.Register(OpFx.RunningTask(), null), OperationViolationCategory.MissingOrMalformedContext);
    }

    [Fact]
    public void Starting_an_attempt_produces_the_started_fact()
    {
        var accepted = OpFx.AssertAccepted(OpFx.Start(OpFx.Fresh(), OpFx.RunningTask("attempt-4"), OpFx.StartContext("oa-1", "attempt-4", at: 70)));

        var fact = Assert.IsType<OperationAttemptStarted>(Assert.Single(accepted.Facts));
        Assert.Equal(OpFx.OperationIdentity, fact.OperationId);
        Assert.Equal(OpFx.OpAttempt("oa-1"), fact.AttemptId);
        Assert.Equal(Fixtures.Attempt("attempt-4"), fact.ExecutionAttemptId);
        Assert.Equal(Fixtures.TaskIdentity, fact.TaskId);
        Assert.Equal(new Timestamp(70), fact.OccurredAt);
    }

    [Fact]
    public void Concluding_an_attempt_produces_the_concluded_fact_with_the_result_classification()
    {
        var active = OpFx.Started(OpFx.Fresh(), "oa-1");

        var success = OpFx.AssertAccepted(OpFx.Complete(active, OpFx.CompleteContext("oa-1", OpFx.Success(), at: 90)));
        var concluded = Assert.IsType<OperationAttemptConcluded>(Assert.Single(success.Facts));
        Assert.Null(concluded.Classification);
        Assert.Equal(new Timestamp(90), concluded.OccurredAt);
        Assert.Equal(Fixtures.Attempt("attempt-2"), concluded.ExecutionAttemptId);

        foreach (var failureClass in FailureClass.All.Where(c => !ReferenceEquals(c, FailureClass.UnknownOutcome)))
        {
            var failed = OpFx.AssertAccepted(OpFx.Complete(active, OpFx.CompleteContext("oa-1", OpFx.Failed(failureClass))));
            var fact = Assert.IsType<OperationAttemptConcluded>(Assert.Single(failed.Facts));
            Assert.Same(failureClass, fact.Classification);
        }
    }

    [Fact]
    public void An_unknown_outcome_adds_the_unknown_outcome_recorded_fact_after_the_concluded_fact()
    {
        var active = OpFx.Started(OpFx.Fresh(), "oa-1");

        var unknown = OpFx.AssertAccepted(OpFx.Complete(active, OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome), at: 95)));

        Assert.Equal([nameof(OperationAttemptConcluded), nameof(UnknownOutcomeRecorded)], Names(unknown.Facts));
        var recorded = unknown.Facts.OfType<UnknownOutcomeRecorded>().Single();
        Assert.Equal(OpFx.OperationIdentity, recorded.OperationId);
        Assert.Equal(OpFx.OpAttempt("oa-1"), recorded.AttemptId);
        Assert.Same(FailureClass.UnknownOutcome, unknown.Facts.OfType<OperationAttemptConcluded>().Single().Classification);
        Assert.True(unknown.RequiresOutcomeReconciliation);
    }

    [Fact]
    public void Recording_a_reconciliation_produces_the_reconciliation_fact_with_the_disposition()
    {
        foreach (var disposition in ReconciliationDisposition.All)
        {
            var unknown = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.UnknownOutcome));
            var accepted = OpFx.AssertAccepted(OpFx.Reconcile(unknown, OpFx.ReconcileContext(disposition, at: 123)));

            var fact = Assert.IsType<OutcomeReconciliationRecorded>(Assert.Single(accepted.Facts));
            Assert.Same(disposition, fact.Disposition);
            Assert.Equal(OpFx.OpAttempt("oa-1"), fact.AttemptId);
            Assert.Equal(new Timestamp(123), fact.OccurredAt);
            Assert.Equal(unknown.TaskId, fact.TaskId);
        }
    }

    [Fact]
    public void Refused_operation_requests_produce_no_facts()
    {
        Assert.DoesNotContain(typeof(OperationRejected).GetProperties(), property => property.Name == "Facts");
        Assert.IsType<OperationRejected>(OpFx.Complete(OpFx.Fresh(), OpFx.CompleteContext("oa-1", OpFx.Success())));
    }

    [Fact]
    public void Operation_decisions_with_equal_inputs_are_equal_including_their_facts()
    {
        var active = OpFx.Started(OpFx.Fresh(), "oa-1");
        var context = OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome));

        Assert.Equal(OpFx.Complete(active, context), OpFx.Complete(active, context));
        Assert.Equal(OpFx.Start(OpFx.Fresh(), OpFx.RunningTask(), OpFx.StartContext("oa-1")), OpFx.Start(OpFx.Fresh(), OpFx.RunningTask(), OpFx.StartContext("oa-1")));
    }

    [Fact]
    public void Core_offers_no_way_to_publish_a_fact()
    {
        var methods = typeof(CoreFact).Assembly.GetExportedTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => !method.IsSpecialName)
            .Select(method => method.Name);

        Assert.DoesNotContain(methods, name => name.Contains("Publish", StringComparison.OrdinalIgnoreCase) || name.Contains("Emit", StringComparison.OrdinalIgnoreCase)
                                               || name.Contains("Send", StringComparison.OrdinalIgnoreCase) || name.Contains("Raise", StringComparison.OrdinalIgnoreCase));
    }
}