using System.Reflection;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

public sealed class DeterminismAndPurityTests
{
    [Fact]
    public void The_same_inputs_always_give_the_same_decision()
    {
        foreach (var from in TaskState.All)
        {
            foreach (var to in TaskState.All)
            {
                var snapshot = Fixtures.Snapshot(from);
                var context = Fixtures.ValidContext(snapshot, to);

                var first = Fixtures.Decide(snapshot, to, context);
                var other = Fixtures.Snapshot(from);
                var second = Fixtures.Decide(other, to, Fixtures.ValidContext(other, to));
                var third = Fixtures.Decide(snapshot, to, context);

                Assert.Equal(first, second);
                Assert.Equal(first, third);
            }
        }
    }

    [Fact]
    public void A_rejection_leaves_the_original_state_unchanged_and_returns_no_partial_state()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var pristine = Fixtures.Snapshot(TaskState.Running);

        TransitionDecision[] rejections =
        [
            Fixtures.Decide(running, TaskState.Paused, new TransitionContext { Timestamp = new Timestamp(1) }),
            Fixtures.Decide(running, TaskState.Created, Fixtures.RichContext()),
            Fixtures.Decide(running, TaskState.Succeeded, TransitionContext.Empty),
            Fixtures.Decide(running, TaskState.Waiting, null),
        ];

        Assert.All(rejections, decision => Assert.IsType<TransitionRejected>(decision));
        Assert.Equal(pristine, running);
        Assert.Same(TaskState.Running, running.State);
        Assert.Equal(pristine.Executor, running.Executor);
        Assert.Equal(pristine.ActiveAttempt, running.ActiveAttempt);
        Assert.Equal(pristine.EndedAttempts.ToArray(), running.EndedAttempts.ToArray());

        // A rejection carries violations only: there is no result state to persist.
        Assert.DoesNotContain(typeof(TransitionRejected).GetProperties(), p => p.Name == "Result");
    }

    [Fact]
    public void An_accepted_decision_does_not_mutate_its_input()
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        var before = Fixtures.Snapshot(TaskState.Ready);

        var accepted = Fixtures.AssertAccepted(
            Fixtures.Decide(ready, TaskState.Running, Fixtures.ValidContext(ready, TaskState.Running)));

        Assert.Equal(before, ready);
        Assert.NotSame(ready, accepted.Result);
        Assert.Same(TaskState.Ready, ready.State);
        Assert.Null(ready.Executor);
    }

    [Fact]
    public void Decide_rejects_a_null_snapshot_as_a_caller_error()
    {
        Assert.Throws<ArgumentNullException>(() => TaskLifecycle.Decide(null!, TaskState.Ready, null));
    }

    [Fact]
    public void Core_references_only_the_base_class_library_and_nothing_outward()
    {
        var core = typeof(TaskLifecycle).Assembly;
        string[] allowed =
        [
            "System.Runtime",
            "System.Collections",
            "System.Collections.Immutable",
            "System.Linq",
            "System.Memory",
            "System.Private.CoreLib",
        ];

        var referenced = core.GetReferencedAssemblies().Select(name => name.Name!).ToList();
        Assert.All(referenced, name => Assert.Contains(name, allowed));

        string[] forbiddenPrefixes =
            ["System.Net", "System.IO", "System.Data", "System.Diagnostics.Process", "System.Threading", "System.Console", "Microsoft."];
        Assert.All(referenced, name =>
            Assert.DoesNotContain(forbiddenPrefixes, prefix => name.StartsWith(prefix, StringComparison.Ordinal)));
    }

    [Fact]
    public void Core_exposes_no_port_persistence_or_policy_types()
    {
        var names = typeof(TaskLifecycle).Assembly.GetExportedTypes().Select(type => type.Name).ToList();

        // Short acronyms and words are matched as whole PascalCase words (so "EnvelopePayload" is not "Pep").
        string[] forbiddenWords = ["Repository", "Port", "Pdp", "Pep", "Publisher", "Clock", "Revision", "Reconciler", "Serializer", "Json", "Protobuf", "Transport"];
        // Longer names are matched as substrings. PolicyReference is a frozen reference type; policy engine/decision logic must not exist.
        string[] forbiddenNames = ["PolicyEngine", "PolicyDecision", "EventBus"];

        Assert.All(names, name =>
        {
            var words = System.Text.RegularExpressions.Regex.Split(name, "(?<!^)(?=[A-Z])");
            Assert.DoesNotContain(words, word => forbiddenWords.Contains(word, StringComparer.Ordinal));
            Assert.DoesNotContain(forbiddenNames, forbidden => name.Contains(forbidden, StringComparison.OrdinalIgnoreCase));
        });
    }
    [Fact]
    public void Core_state_carries_no_repository_revision_semantics()
    {
        var members = typeof(TaskSnapshot).GetProperties().Select(p => p.Name)
            .Concat(typeof(TransitionContext).GetProperties().Select(p => p.Name))
            .Concat(typeof(TransitionAccepted).GetProperties().Select(p => p.Name));

        Assert.All(members, name =>
        {
            Assert.DoesNotContain("Revision", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Version", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ETag", name, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void The_public_engine_has_no_time_or_randomness_inputs_of_its_own()
    {
        var methods = typeof(TaskLifecycle).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Type[] ambient = [typeof(DateTime), typeof(DateTimeOffset), typeof(Random), typeof(TimeProvider)];

        Assert.All(methods, method =>
            Assert.DoesNotContain(method.GetParameters(), p => ambient.Contains(p.ParameterType)));
    }

    /// <summary>
    /// A seeded pseudo-random walk over valid, partially invalid and empty requests.
    /// After every step Core invariants must hold; rejections must leave the Task unchanged.
    /// </summary>
    [Fact]
    public void A_long_seeded_walk_never_breaks_a_core_invariant()
    {
        var random = new Random(20261009);
        var snapshot = TaskSnapshot.NewTask(Fixtures.TaskIdentity);
        var counter = 0;
        var accepted = 0;
        var rejected = 0;
        var terminalReached = 0;
        var visited = new HashSet<string>();

        for (var step = 0; step < 20000; step++)
        {
            var target = TaskState.All[random.Next(TaskState.All.Count)];
            var mode = random.Next(5);

            // The oracle only describes canonical transitions; for others use a stand-in target.
            var oracleTarget = TaskLifecycle.IsCanonical(snapshot.State, target) ? target : TaskState.Cancelled;
            var context = snapshot.State.IsTerminal ? TransitionContext.Empty : Fixtures.ValidContext(snapshot, oracleTarget);
            context = mode switch
            {
                1 => TransitionContext.Empty,
                2 => Fixtures.RichContext(),
                3 => RemoveRandomField(context, random),
                _ => context,
            };

            context = context with
            {
                NewExecutionAttemptId = context.NewExecutionAttemptId is null ? null : Fixtures.Attempt($"walk-{counter++}"),
                WaitReason = context.WaitReason is null
                    ? null
                    : random.Next(4) == 0
                        ? WaitReason.Create($"CUSTOM_{random.Next(3)}")
                        : WaitReason.Known[random.Next(WaitReason.Known.Count)],
            };

            var before = snapshot with { };
            var decision = TaskLifecycle.Decide(snapshot, target, context);

            Assert.Equal(before, snapshot);

            if (decision is TransitionAccepted accept)
            {
                accepted++;
                Assert.True(TaskLifecycle.IsCanonical(snapshot.State, target));
                Assert.False(snapshot.State.IsTerminal);
                Assert.Empty(accept.Result.Validate());
                visited.Add($"{snapshot.State.Name}>{target.Name}");
                snapshot = accept.Result;
                if (snapshot.State.IsTerminal)
                {
                    terminalReached++;
                    snapshot = TaskSnapshot.NewTask(Fixtures.TaskIdentity);
                }
            }
            else
            {
                rejected++;
                Assert.IsType<TransitionRejected>(decision);
            }

            Assert.Empty(snapshot.Validate());
        }

        Assert.True(accepted > 500, $"walk accepted only {accepted} steps");
        Assert.True(rejected > 500, $"walk rejected only {rejected} steps");
        Assert.True(terminalReached > 20, $"walk reached terminal only {terminalReached} times");
        Assert.True(visited.Count >= 17, $"walk visited only {visited.Count} distinct transitions");
    }

    private static TransitionContext RemoveRandomField(TransitionContext context, Random random)
    {
        var present = Fixtures.ContextFields.Where(field => field.Has(context)).ToList();
        return present.Count == 0 ? context : present[random.Next(present.Count)].Remove(context);
    }
}