using System.Reflection;
using Jarvis.Core.Failure;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

public sealed class FailureModelTests
{
    private static ProducedReference Produced(string value) => ProducedReference.Create(value);

    // ---- the four frozen failure classes ------------------------------------------------------

    [Fact]
    public void There_are_exactly_the_four_frozen_failure_classes()
    {
        Assert.Equal(
            ["TRANSIENT_FAILURE", "POLICY_FAILURE", "UNKNOWN_OUTCOME", "PERMANENT_FAILURE"],
            FailureClass.All.Select(c => c.Name).ToArray());
        Assert.Equal(4, FailureClass.All.Distinct().Count());
        Assert.Empty(typeof(FailureClass).GetConstructors());
    }

    [Fact]
    public void A_forged_or_missing_failure_class_is_not_canonical_and_cannot_classify_a_result()
    {
        var forged = Fixtures.Forge<FailureClass>();

        Assert.False(FailureClass.IsCanonical(forged));
        Assert.False(FailureClass.IsCanonical(null));
        Assert.Throws<ArgumentException>(() => ExecutionResult.Classified(forged));
        Assert.Throws<ArgumentNullException>(() => ExecutionResult.Classified(null!));
    }

    [Fact]
    public void Each_class_states_only_what_the_frozen_text_says_it_permits()
    {
        // Transient: a retry decision may be made.
        Assert.True(FailureClass.TransientFailure.IsKnownFailure);
        Assert.True(FailureClass.TransientFailure.PermitsRetryDecision);

        // Policy: a known failure that is never retried blindly.
        Assert.True(FailureClass.PolicyFailure.IsKnownFailure);
        Assert.False(FailureClass.PolicyFailure.PermitsRetryDecision);

        // Unknown Outcome: neither a failure nor a success; reconciliation where harmful duplication is possible.
        Assert.False(FailureClass.UnknownOutcome.IsKnownFailure);
        Assert.False(FailureClass.UnknownOutcome.PermitsRetryDecision);
        Assert.True(FailureClass.UnknownOutcome.RequiresReconciliationWhenDuplicationPossible);

        // Permanent: may support a Task-level failure decision.
        Assert.True(FailureClass.PermanentFailure.IsKnownFailure);
        Assert.False(FailureClass.PermanentFailure.PermitsRetryDecision);
        Assert.True(FailureClass.PermanentFailure.MaySupportTaskLevelFailure);

        // Each permission belongs to exactly one class.
        Assert.Single(FailureClass.All, c => c.PermitsRetryDecision);
        Assert.Single(FailureClass.All, c => c.RequiresReconciliationWhenDuplicationPossible);
        Assert.Single(FailureClass.All, c => c.MaySupportTaskLevelFailure);
        Assert.Single(FailureClass.All, c => !c.IsKnownFailure);
    }

    // ---- execution result ---------------------------------------------------------------------

    [Fact]
    public void A_success_is_not_a_classified_failure()
    {
        var success = ExecutionResult.Success();

        Assert.True(success.IsSuccess);
        Assert.Null(success.Classification);
        Assert.False(success.IsUnknownOutcome);
        Assert.False(success.IsKnownFailure);
        Assert.Empty(success.ProducedReferences);
        Assert.Null(success.ExternalEffect);
    }

    [Fact]
    public void Every_classification_yields_a_result_that_is_not_a_success()
    {
        foreach (var failureClass in FailureClass.All)
        {
            var result = ExecutionResult.Classified(failureClass);

            Assert.False(result.IsSuccess);
            Assert.Same(failureClass, result.Classification);
            Assert.Equal(failureClass.IsKnownFailure, result.IsKnownFailure);
            Assert.Equal(ReferenceEquals(failureClass, FailureClass.UnknownOutcome), result.IsUnknownOutcome);
        }
    }

    [Fact]
    public void An_unknown_outcome_is_neither_a_success_nor_a_known_failure()
    {
        var unknown = ExecutionResult.Classified(FailureClass.UnknownOutcome);

        Assert.False(unknown.IsSuccess);
        Assert.False(unknown.IsKnownFailure);
        Assert.True(unknown.IsUnknownOutcome);
    }

    [Fact]
    public void A_result_may_carry_produced_references_and_an_external_effect_status_for_success_or_failure()
    {
        var effect = ExternalEffectStatus.Create("effect-applied");
        var success = ExecutionResult.Success([Produced("artifact-1"), Produced("artifact-2")], effect);
        var failed = ExecutionResult.Classified(FailureClass.PermanentFailure, [Produced("partial-1")], effect);

        Assert.Equal(["artifact-1", "artifact-2"], success.ProducedReferences.Select(r => r.Value).ToArray());
        Assert.Equal(effect, success.ExternalEffect);
        Assert.Equal(["partial-1"], failed.ProducedReferences.Select(r => r.Value).ToArray());
        Assert.Equal(effect, failed.ExternalEffect);
    }

    [Fact]
    public void Results_compare_by_value()
    {
        Assert.Equal(ExecutionResult.Success(), ExecutionResult.Success());
        Assert.Equal(ExecutionResult.Success([Produced("a")]), ExecutionResult.Success([Produced("a")]));
        Assert.Equal(
            ExecutionResult.Classified(FailureClass.TransientFailure).GetHashCode(),
            ExecutionResult.Classified(FailureClass.TransientFailure).GetHashCode());

        Assert.NotEqual(ExecutionResult.Success(), ExecutionResult.Classified(FailureClass.TransientFailure));
        Assert.NotEqual(ExecutionResult.Classified(FailureClass.TransientFailure), ExecutionResult.Classified(FailureClass.PolicyFailure));
        Assert.NotEqual(ExecutionResult.Success([Produced("a")]), ExecutionResult.Success([Produced("b")]));
        Assert.NotEqual(ExecutionResult.Success([Produced("a"), Produced("b")]), ExecutionResult.Success([Produced("b"), Produced("a")]));
        Assert.NotEqual(ExecutionResult.Success(), ExecutionResult.Success(null, ExternalEffectStatus.Create("x")));
    }

    [Fact]
    public void A_result_is_immutable_and_copies_the_references_it_is_given()
    {
        var source = new List<ProducedReference> { Produced("a") };
        var result = ExecutionResult.Success(source);

        source.Add(Produced("b"));
        source.Clear();

        Assert.Equal(["a"], result.ProducedReferences.Select(r => r.Value).ToArray());
        Assert.All(typeof(ExecutionResult).GetProperties(), property => Assert.Null(property.SetMethod));
        Assert.Empty(typeof(ExecutionResult).GetConstructors());
    }

    [Fact]
    public void A_result_holds_typed_references_only_so_it_cannot_carry_free_text_or_chain_of_thought()
    {
        Assert.All(typeof(ExecutionResult).GetProperties(), property =>
        {
            Assert.NotEqual(typeof(string), property.PropertyType);
            Assert.NotEqual(typeof(object), property.PropertyType);
        });

        Assert.DoesNotContain(
            typeof(ExecutionResult).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .SelectMany(method => method.GetParameters()),
            parameter => parameter.ParameterType == typeof(string));
    }

    [Fact]
    public void Invalid_produced_reference_and_effect_values_are_rejected()
    {
        foreach (var invalid in new string?[] { null, "", " ", "\t" })
        {
            Assert.False(ProducedReference.TryCreate(invalid, out _));
            Assert.False(ExternalEffectStatus.TryCreate(invalid, out _));
            Assert.Throws<ArgumentException>(() => ProducedReference.Create(invalid!));
            Assert.Throws<ArgumentException>(() => ExternalEffectStatus.Create(invalid!));
        }
    }

    // ---- classification is not Task state; result is not termination -------------------------

    [Fact]
    public void The_failure_model_has_no_dependency_on_the_task_lifecycle()
    {
        var failureTypes = typeof(FailureClass).Assembly.GetExportedTypes().Where(type => type.Namespace == "Jarvis.Core.Failure").ToList();
        Assert.NotEmpty(failureTypes);

        var referenced = failureTypes.SelectMany(Fixtures.MemberTypes).Select(type => type.Namespace).Distinct().ToList();
        Assert.DoesNotContain("Jarvis.Core.Lifecycle", referenced);
    }

    [Fact]
    public void The_task_lifecycle_has_no_dependency_on_failure_classifications_or_results()
    {
        var lifecycleTypes = typeof(TaskLifecycle).Assembly.GetExportedTypes().Where(type => type.Namespace == "Jarvis.Core.Lifecycle").ToList();
        Assert.NotEmpty(lifecycleTypes);

        var referenced = lifecycleTypes.SelectMany(Fixtures.MemberTypes).Select(type => type.Namespace).Distinct().ToList();
        Assert.DoesNotContain("Jarvis.Core.Failure", referenced);
    }

    [Fact]
    public void A_failure_classification_never_changes_Task_state()
    {
        foreach (var failureClass in FailureClass.All)
        {
            var running = Fixtures.Snapshot(TaskState.Running);
            var before = Fixtures.Snapshot(TaskState.Running);

            // Producing a classified result is a pure value; nothing in Core links it to a Task.
            var result = ExecutionResult.Classified(failureClass);
            Assert.False(result.IsSuccess);

            Assert.Equal(before, running);
            Assert.Same(TaskState.Running, running.State);
            Assert.NotNull(running.Executor);
            Assert.NotNull(running.ActiveAttempt);
        }
    }

    [Fact]
    public void Lifecycle_decisions_are_identical_whatever_failure_class_the_attempt_work_had()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var transitions = TaskLifecycle.CanonicalTransitions.Where(t => ReferenceEquals(t.From, TaskState.Running)).ToList();
        Assert.Equal(6, transitions.Count);

        foreach (var transition in transitions)
        {
            var context = Fixtures.ValidContext(running, transition.To);
            var baseline = Fixtures.Decide(running, transition.To, context);

            foreach (var failureClass in FailureClass.All)
            {
                _ = ExecutionResult.Classified(failureClass);
                Assert.Equal(baseline, Fixtures.Decide(running, transition.To, context));
            }
        }
    }

    [Fact]
    public void Result_and_attempt_termination_are_unrelated_types_that_never_convert_into_each_other()
    {
        Type[] types = [typeof(ExecutionResult), typeof(AttemptTerminationReason), typeof(FailureClass)];

        Assert.Equal(3, types.Distinct().Count());
        Assert.All(types, type => Assert.Equal(typeof(object), type.BaseType));
        Assert.All(types, type =>
            Assert.DoesNotContain(type.GetMethods(BindingFlags.Public | BindingFlags.Static), m => m.Name is "op_Implicit" or "op_Explicit"));
        Assert.DoesNotContain(typeof(ExecutionResult).GetProperties(), p => p.PropertyType == typeof(AttemptTerminationReason));
        Assert.DoesNotContain(typeof(AttemptTerminationReason).GetProperties(), p => p.PropertyType == typeof(ExecutionResult) || p.PropertyType == typeof(FailureClass));
    }

    [Fact]
    public void Every_termination_reason_can_coexist_with_no_result_a_success_or_any_classification()
    {
        // An attempt may stop without any business result, and a result says nothing about why an attempt stopped.
        ExecutionResult?[] results =
        [
            null,
            ExecutionResult.Success(),
            .. FailureClass.All.Select(c => ExecutionResult.Classified(c)),
        ];

        var pairs = (from reason in AttemptTerminationReason.All from result in results select (reason, result)).ToList();

        Assert.Equal(7 * 6, pairs.Count);
        Assert.Equal(pairs.Count, pairs.Distinct().Count());
        Assert.Contains(pairs, p => ReferenceEquals(p.reason, AttemptTerminationReason.Waiting) && p.result is null);
        Assert.Contains(pairs, p => ReferenceEquals(p.reason, AttemptTerminationReason.Completed) && p.result is { IsSuccess: true });
        Assert.Contains(pairs, p => ReferenceEquals(p.reason, AttemptTerminationReason.AttemptFailure) && p.result is null);
    }

    [Fact]
    public void An_attempt_can_end_with_a_termination_reason_and_no_result_at_all()
    {
        var running = Fixtures.Snapshot(TaskState.Running);

        // The lifecycle takes a termination reason and has no result parameter: no result is needed.
        var accepted = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Waiting, Fixtures.ValidContext(running, TaskState.Waiting)));

        Assert.Same(TaskState.Waiting, accepted.Result.State);
        Assert.DoesNotContain(typeof(TransitionContext).GetProperties(), p => p.PropertyType.Namespace == "Jarvis.Core.Failure");
    }

    [Fact]
    public void The_slice_adds_no_retry_or_orchestration_behavior()
    {
        var methods = typeof(FailureClass).Assembly.GetExportedTypes()
            .Where(type => type.Namespace == "Jarvis.Core.Failure")
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => !method.IsSpecialName)
            .Select(method => method.Name)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.DoesNotContain(methods, name => name.Contains("Retry", StringComparison.OrdinalIgnoreCase) && name != "get_PermitsRetryDecision");
        Assert.DoesNotContain(methods, name => name.Contains("Schedule", StringComparison.OrdinalIgnoreCase) || name.Contains("Orchestrat", StringComparison.OrdinalIgnoreCase));
    }
}