using System.Reflection;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

/// <summary>Task boundary, dependencies, immutability, determinism and invariants of the Operation model.</summary>
public sealed class OperationBoundaryTests
{
    // ---- the Task is never changed by an Operation decision ------------------------------------

    [Fact]
    public void No_operation_decision_changes_the_task()
    {
        var task = OpFx.RunningTask();
        var before = task with { };

        var operation = OpFx.Fresh();
        var started = OpFx.AssertAccepted(OpFx.Start(operation, task, OpFx.StartContext("oa-1"))).Result;
        OpFx.AssertRejected(OpFx.Start(started, task, OpFx.StartContext("oa-2")), OperationViolationCategory.AttemptSequencing);
        var unknown = OpFx.AssertAccepted(OpFx.Complete(started, OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome))));
        OpFx.AssertAccepted(OpFx.Reconcile(unknown.Result, OpFx.ReconcileContext(ReconciliationDisposition.SafeFurtherExecution)));

        Assert.Equal(before, task);
        Assert.Same(TaskState.Running, task.State);
        Assert.Equal(before.Executor, task.Executor);
        Assert.Equal(before.ActiveAttempt, task.ActiveAttempt);
    }

    [Fact]
    public void Operation_decisions_carry_no_task_state_only_the_data_of_a_requested_transition()
    {
        Assert.DoesNotContain(typeof(OperationAccepted).GetProperties(), p => p.PropertyType == typeof(TaskSnapshot));
        Assert.DoesNotContain(typeof(OperationRejected).GetProperties(), p => p.PropertyType == typeof(TaskSnapshot));
        Assert.DoesNotContain(
            typeof(OperationExecution).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly),
            m => m.ReturnType == typeof(TaskSnapshot) || m.ReturnType == typeof(TransitionDecision) || m.ReturnType == typeof(TransitionAccepted));

        // Only registering an Operation and starting an attempt read the Task, and each reads an immutable snapshot.
        var takingTask = typeof(OperationExecution).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(TaskSnapshot)))
            .Select(m => m.Name)
            .Order(StringComparer.Ordinal);
        Assert.Equal([nameof(OperationExecution.Register), nameof(OperationExecution.StartAttempt)], takingTask);
    }

    [Fact]
    public void A_task_lifecycle_decision_is_the_same_whatever_the_operations_did()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var context = Fixtures.ValidContext(running, TaskState.Waiting);
        var baseline = Fixtures.Decide(running, TaskState.Waiting, context);

        var operation = OpFx.Fresh();
        operation = OpFx.Started(operation, "oa-1", "attempt-2", OpFx.RunningTask("attempt-2"));
        operation = OpFx.Completed(operation, "oa-1", OpFx.Failed(FailureClass.UnknownOutcome));

        Assert.Equal(baseline, Fixtures.Decide(running, TaskState.Waiting, context));
        Assert.Equal(Fixtures.Snapshot(TaskState.Running), running);
    }

    // ---- dependency boundaries -----------------------------------------------------------------

    private static IEnumerable<string?> NamespacesReferencedBy(string ns) =>
        typeof(Operation).Assembly.GetExportedTypes()
            .Where(type => type.Namespace == ns)
            .SelectMany(Fixtures.MemberTypes)
            .Select(type => type.Namespace)
            .Distinct();

    [Theory]
    [InlineData("Jarvis.Core.Lifecycle")]
    [InlineData("Jarvis.Core.Failure")]
    [InlineData("Jarvis.Core.Contracts")]
    [InlineData("Jarvis.Core.Reconciliation")]
    [InlineData("Jarvis.Core.Identity")]
    public void Nothing_depends_on_the_operation_model(string ns)
    {
        Assert.DoesNotContain("Jarvis.Core.Operations", NamespacesReferencedBy(ns));
    }

    [Fact]
    public void The_operation_model_depends_only_on_the_lifecycle_failure_reconciliation_and_identity_vocabulary()
    {
        var referenced = NamespacesReferencedBy("Jarvis.Core.Operations").Where(ns => ns is not null && ns.StartsWith("Jarvis.Core", StringComparison.Ordinal)).ToList();

        Assert.DoesNotContain("Jarvis.Core.Contracts", referenced);
        Assert.All(referenced, ns => Assert.Contains(ns, new[]
        {
            "Jarvis.Core", "Jarvis.Core.Operations", "Jarvis.Core.Lifecycle", "Jarvis.Core.Failure",
            "Jarvis.Core.Reconciliation", "Jarvis.Core.Identity", "Jarvis.Core.Facts",
        }));
    }

    [Fact]
    public void The_operation_model_creates_no_identity_and_performs_no_external_work()
    {
        Type[] identityTypes =
            [typeof(OperationId), typeof(OperationAttemptId), typeof(ExecutionAttemptId), typeof(TaskId), typeof(EventId), typeof(MessageId)];

        var methods = typeof(Operation).Assembly.GetExportedTypes()
            .Where(type => type.Namespace == "Jarvis.Core.Operations")
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => !method.IsSpecialName)
            .ToList();

        // No operation method returns an identity: identities arrive in the context and are only recorded.
        Assert.DoesNotContain(methods, method => identityTypes.Contains(method.ReturnType));

        // No asynchronous, I/O or clock-shaped API: methods are synchronous and return values.
        Assert.DoesNotContain(
            methods,
            method => method.ReturnType == typeof(System.Threading.Tasks.Task)
                      || method.ReturnType == typeof(System.Threading.Tasks.ValueTask)
                      || (method.ReturnType.IsGenericType
                          && (method.ReturnType.GetGenericTypeDefinition() == typeof(System.Threading.Tasks.Task<>)
                              || method.ReturnType.GetGenericTypeDefinition() == typeof(System.Threading.Tasks.ValueTask<>))));
        Assert.DoesNotContain(
            methods.SelectMany(method => method.GetParameters()),
            parameter => parameter.ParameterType == typeof(DateTime) || parameter.ParameterType == typeof(DateTimeOffset) || parameter.ParameterType == typeof(TimeProvider));
    }

    // ---- immutability and determinism ----------------------------------------------------------

    [Fact]
    public void The_operation_and_its_records_and_decisions_are_immutable()
    {
        Type[] types =
            [typeof(Operation), typeof(ActiveOperationAttempt), typeof(CompletedOperationAttempt), typeof(OperationReconciliation),
             typeof(OperationAccepted), typeof(OperationRejected), typeof(RequiredTaskTransition), typeof(OperationViolation)];

        foreach (var type in types)
        {
            Assert.All(
                type.GetProperties().Where(property => property.DeclaringType == type),
                property => Assert.True(
                    property.SetMethod is null || property.SetMethod.ReturnParameter.GetRequiredCustomModifiers().Any(),
                    $"{type.Name}.{property.Name} is mutable"));
        }

        Assert.Empty(typeof(OperationAccepted).GetConstructors());
        Assert.Empty(typeof(OperationRejected).GetConstructors());
    }

    [Fact]
    public void An_operation_copies_the_lists_it_is_given()
    {
        var attempts = new List<CompletedOperationAttempt>
        {
            new(OpFx.OpAttempt("oa-1"), Fixtures.Attempt("attempt-2"), new Timestamp(1), new Timestamp(2), OpFx.Failed(FailureClass.TransientFailure)),
        };
        var operation = new Operation(Fixtures.TaskIdentity, OpFx.OperationIdentity, attempts, null, null);

        attempts.Clear();

        Assert.Single(operation.CompletedAttempts);
    }

    [Fact]
    public void The_same_inputs_always_give_the_same_decision()
    {
        var operation = OpFx.AfterFirstAttempt(OpFx.Failed(FailureClass.TransientFailure));
        var task = OpFx.RunningTask();

        foreach (var context in new[] { OpFx.StartContext("oa-2"), OpFx.StartContext("oa-2").WithSafeRetry(), OpFx.StartContext("oa-1").WithSafeRetry() })
        {
            var first = OpFx.Start(operation, task, context);
            for (var repeat = 0; repeat < 20; repeat++)
            {
                Assert.Equal(first, OpFx.Start(operation, task, context));
            }
        }

        var active = OpFx.Started(OpFx.Fresh(), "oa-1");
        var completion = OpFx.CompleteContext("oa-1", OpFx.Failed(FailureClass.UnknownOutcome));
        Assert.Equal(OpFx.Complete(active, completion), OpFx.Complete(active, completion));
    }

    // ---- inconsistent stored operations are rejected -------------------------------------------

    private static CompletedOperationAttempt Done(string id, ExecutionResult result, string executionAttempt = "attempt-2") =>
        new(OpFx.OpAttempt(id), Fixtures.Attempt(executionAttempt), new Timestamp(1), new Timestamp(2), result);

    public static TheoryData<string> InconsistentCases() => new()
    {
        "duplicate-completed-id", "active-reuses-completed-id", "attempt-after-success", "attempt-after-permanent",
        "active-after-unresolved-unknown", "attempt-after-unresolved-unknown", "orphan-reconciliation",
        "reconciliation-of-non-unknown", "duplicate-reconciliation",
    };

    private static Operation Inconsistent(string name)
    {
        var task = Fixtures.TaskIdentity;
        var id = OpFx.OperationIdentity;
        var transient = OpFx.Failed(FailureClass.TransientFailure);
        var unknown = OpFx.Failed(FailureClass.UnknownOutcome);
        var recon = new OperationReconciliation(OpFx.OpAttempt("oa-1"), new ReconciliationDispositionEvidence(ReconciliationDisposition.Unresolved, Fixtures.Evidence("r")), new Timestamp(3));
        var active = new ActiveOperationAttempt(OpFx.OpAttempt("oa-9"), Fixtures.Attempt("attempt-2"), new Timestamp(5));

        return name switch
        {
            "duplicate-completed-id" => new Operation(task, id, [Done("oa-1", transient), Done("oa-1", transient)], null, null),
            "active-reuses-completed-id" => new Operation(task, id, [Done("oa-1", transient)], active with { Id = OpFx.OpAttempt("oa-1") }, null),
            "attempt-after-success" => new Operation(task, id, [Done("oa-1", OpFx.Success()), Done("oa-2", transient)], null, null),
            "attempt-after-permanent" => new Operation(task, id, [Done("oa-1", OpFx.Failed(FailureClass.PermanentFailure))], active, null),
            "active-after-unresolved-unknown" => new Operation(task, id, [Done("oa-1", unknown)], active, null),
            "attempt-after-unresolved-unknown" => new Operation(task, id, [Done("oa-1", unknown), Done("oa-2", transient)], null, [recon]),
            "orphan-reconciliation" => new Operation(task, id, [Done("oa-1", transient)], null, [recon]),
            "reconciliation-of-non-unknown" => new Operation(task, id, [Done("oa-1", OpFx.Success())], null, [recon]),
            "duplicate-reconciliation" => new Operation(task, id, [Done("oa-1", unknown)], null, [recon, recon]),
            _ => throw new ArgumentException(name),
        };
    }

    [Theory]
    [MemberData(nameof(InconsistentCases))]
    public void An_inconsistent_operation_is_reported_and_no_decision_is_made_on_it(string name)
    {
        var operation = Inconsistent(name);

        Assert.NotEmpty(operation.Validate());
        OpFx.AssertRejected(OpFx.Start(operation, OpFx.RunningTask(), OpFx.StartContext("oa-new").WithSafeRetry()), OperationViolationCategory.InconsistentInputOperation);
        OpFx.AssertRejected(OpFx.Complete(operation, OpFx.CompleteContext("oa-9", OpFx.Success())), OperationViolationCategory.InconsistentInputOperation);
        OpFx.AssertRejected(OpFx.Reconcile(operation, OpFx.ReconcileContext(ReconciliationDisposition.SafeFurtherExecution)), OperationViolationCategory.InconsistentInputOperation);
    }

    // ---- a long seeded walk --------------------------------------------------------------------

    [Fact]
    public void A_long_seeded_walk_never_breaks_an_operation_invariant()
    {
        var random = new Random(20261010);
        var operation = OpFx.Fresh("walk-0");
        var counter = 0;
        var executionAttempt = 0;
        var accepted = 0;
        var rejected = 0;
        var closedReached = 0;
        var unknownReached = 0;

        FailureClass?[] classes = [null, .. FailureClass.All];

        for (var step = 0; step < 15000; step++)
        {
            OperationDecision decision;
            var beforeSnapshot = operation;
            var action = random.Next(3);

            if (random.Next(10) == 0)
            {
                executionAttempt++;
            }

            if (action == 0)
            {
                var context = OpFx.StartContext($"oa-{random.Next(counter + 1)}-{random.Next(3)}", $"attempt-{executionAttempt}");
                context = random.Next(2) == 0 ? context.WithSafeRetry() : context;
                context = random.Next(2) == 0 ? context.WithPolicyEligibility() : context;
                var wrongExecution = random.Next(8) == 0;
                var task = OpFx.RunningTask(wrongExecution ? "attempt-other" : $"attempt-{executionAttempt}");
                decision = OperationExecution.StartAttempt(operation, task, context);
            }
            else if (action == 1)
            {
                var activeId = operation.ActiveAttempt?.Id.Value ?? "none";
                var failureClass = classes[random.Next(classes.Length)];
                var result = failureClass is null ? OpFx.Success() : OpFx.Failed(failureClass);
                decision = OperationExecution.CompleteAttempt(operation, OpFx.CompleteContext(random.Next(10) == 0 ? "wrong" : activeId, result));
            }
            else
            {
                var disposition = ReconciliationDisposition.All[random.Next(ReconciliationDisposition.All.Count)];
                decision = OperationExecution.RecordReconciliation(operation, OpFx.ReconcileContext(disposition));
            }

            Assert.Equal(beforeSnapshot, operation);

            if (decision is OperationAccepted ok)
            {
                accepted++;
                Assert.Empty(ok.Result.Validate());
                if (ok.Change == OperationChange.AttemptStarted)
                {
                    // A start was only possible on an open, unblocked Operation with no attempt in flight.
                    Assert.False(operation.IsSucceeded || operation.IsTerminallyFailed || operation.HasUnresolvedUnknownOutcome || operation.HasActiveAttempt);
                }

                if (ok.RequiresOutcomeReconciliation)
                {
                    unknownReached++;
                    Assert.True(ok.Result.HasUnresolvedUnknownOutcome);
                }

                operation = ok.Result;
            }
            else
            {
                rejected++;
                Assert.IsType<OperationRejected>(decision);
            }

            // Structural invariants after every step.
            Assert.True(operation.ActiveAttempt is null || !operation.UsesAttemptId(operation.ActiveAttempt.Id) || operation.CompletedAttempts.All(a => !a.Id.Equals(operation.ActiveAttempt.Id)));
            Assert.Equal(operation.CompletedAttempts.Length, operation.CompletedAttempts.Select(a => a.Id).Distinct().Count());
            Assert.Equal(OperationId.Create("walk-" + operation.Id.Value["walk-".Length..]), operation.Id);

            if (operation.IsSucceeded || operation.IsTerminallyFailed)
            {
                closedReached++;
                operation = OpFx.Fresh($"walk-{++counter}");
            }
        }

        Assert.True(accepted > 500, $"walk accepted only {accepted}");
        Assert.True(rejected > 500, $"walk rejected only {rejected}");
        Assert.True(closedReached > 20, $"walk closed only {closedReached} operations");
        Assert.True(unknownReached > 10, $"walk reached unknown outcome only {unknownReached} times");
    }
}