using System.Reflection;
using System.Runtime.CompilerServices;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Core.Tests;

/// <summary>
/// Shared test data. ValidContext is an independent oracle: it spells out, per frozen transition,
/// the minimal context CORE-IMPLEMENTATION-DESIGN requires, without using the engine's own rules.
/// Everything is a literal value: no clock, no randomness, no infrastructure.
/// </summary>
internal static class Fixtures
{
    public static readonly TaskId TaskIdentity = TaskId.Create("task-1");

    public static EvidenceReference Evidence(string value) => EvidenceReference.Create(value);

    public static ExecutorReference Executor(string value = "executor-1") => ExecutorReference.Create(value);

    public static ExecutionAttemptId Attempt(string value) => ExecutionAttemptId.Create(value);

    /// <summary>An ended Task Execution Attempt in a Task's history (by default it ended because the attempt failed).</summary>
    public static EndedExecutionAttempt Ended(string value, AttemptTerminationReason? termination = null) =>
        new(Attempt(value), termination ?? AttemptTerminationReason.AttemptFailure);

    public static TaskState State(string name) =>
        TaskState.TryParse(name, out var state) ? state : throw new ArgumentException($"Unknown state {name}", nameof(name));

    /// <summary>Builds an instance that bypasses the private constructor (an "undefined" value).</summary>
    public static T Forge<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    /// <summary>A consistent snapshot for each state. RUNNING has an executor and attempt-2; others have none.</summary>
    public static TaskSnapshot Snapshot(TaskState state, WaitReason? waitReason = null)
    {
        if (ReferenceEquals(state, TaskState.Created))
        {
            return TaskSnapshot.NewTask(TaskIdentity);
        }

        EndedExecutionAttempt[] ended = [Ended("attempt-1")];
        if (ReferenceEquals(state, TaskState.Running))
        {
            return new TaskSnapshot(TaskIdentity, state, null, Executor(), Attempt("attempt-2"), ended);
        }

        if (ReferenceEquals(state, TaskState.Waiting))
        {
            return new TaskSnapshot(TaskIdentity, state, waitReason ?? WaitReason.Dependency, null, null, ended);
        }

        return new TaskSnapshot(TaskIdentity, state, null, null, null, ended);
    }

    /// <summary>Calls the engine and proves the input snapshot was not changed by the call.</summary>
    public static TransitionDecision Decide(TaskSnapshot snapshot, TaskState target, TransitionContext? context)
    {
        var before = snapshot with { };
        var state = snapshot.State;
        var executor = snapshot.Executor;
        var attempt = snapshot.ActiveAttempt;
        var waitReason = snapshot.WaitReason;
        var ended = snapshot.EndedAttempts.ToArray();

        var decision = TaskLifecycle.Decide(snapshot, target, context);

        Assert.Equal(before, snapshot);
        Assert.Same(state, snapshot.State);
        Assert.Same(executor, snapshot.Executor);
        Assert.Same(attempt, snapshot.ActiveAttempt);
        Assert.Same(waitReason, snapshot.WaitReason);
        Assert.Equal(ended, snapshot.EndedAttempts.ToArray());
        return decision;
    }

    public static TransitionAccepted AssertAccepted(TransitionDecision decision)
    {
        var accepted = Assert.IsType<TransitionAccepted>(decision);
        Assert.True(accepted.IsAccepted);
        Assert.Empty(accepted.Result.Validate());
        return accepted;
    }

    public static TransitionRejected AssertRejected(TransitionDecision decision, ViolationCategory category, string? rule = null)
    {
        var rejected = Assert.IsType<TransitionRejected>(decision);
        Assert.False(rejected.IsAccepted);
        Assert.NotEmpty(rejected.Violations);
        Assert.Equal(category, rejected.PrimaryCategory);
        if (rule is not null)
        {
            Assert.Contains(rejected.Violations, v => v.Category == category && v.Rule == rule);
        }

        return rejected;
    }

    public static WaitReason ReasonFor(string name) =>
        WaitReason.Known.Single(reason => reason.Name == name);

    /// <summary>
    /// The minimal context for a canonical transition, written from the frozen table.
    /// Variants: "handoff" and "runtimeInterruption" (RUNNING to READY) select the termination reason.
    /// </summary>
    public static TransitionContext ValidContext(TaskSnapshot snapshot, TaskState to, string variant = "default")
    {
        var from = snapshot.State.Name;
        var target = to.Name;
        var context = new TransitionContext { Timestamp = new Timestamp(100) };

        if ((from == "CREATED" && target == "READY") || target == "CANCELLED" || target == "FAILED")
        {
            context = context with { Cause = Evidence("cause") };
        }

        if (target == "CANCELLED" || target == "PAUSED" || (from == "PAUSED" && target == "READY"))
        {
            context = context with { ControlAuthorization = Evidence("control-authorization") };
        }

        if (from == "READY" && target == "RUNNING")
        {
            context = context with { Executor = Executor("executor-2"), NewExecutionAttemptId = Attempt("attempt-3") };
        }

        if (from == "RUNNING")
        {
            var termination = target switch
            {
                "READY" => variant switch
                {
                    "handoff" => AttemptTerminationReason.Handoff,
                    "runtimeInterruption" => AttemptTerminationReason.RuntimeInterruption,
                    _ => AttemptTerminationReason.AttemptFailure,
                },
                "WAITING" => AttemptTerminationReason.Waiting,
                "PAUSED" => AttemptTerminationReason.Paused,
                "SUCCEEDED" => AttemptTerminationReason.Completed,
                "FAILED" => AttemptTerminationReason.AttemptFailure,
                "CANCELLED" => AttemptTerminationReason.Cancelled,
                _ => null,
            };
            context = context with { AttemptTermination = termination };

            if (target == "READY" && variant == "handoff")
            {
                context = context with { HandoffRecord = Evidence("handoff-record") };
            }

            if (target == "WAITING")
            {
                context = context with { WaitReason = WaitReason.Approval };
            }

            if (target == "PAUSED")
            {
                context = context with { SafeBoundaryEvidence = Evidence("safe-boundary") };
            }
        }

        var leavingOutcomeReconciliation = from == "WAITING" && snapshot.WaitReason!.IsOutcomeReconciliation;

        if (target == "SUCCEEDED" && !leavingOutcomeReconciliation)
        {
            context = context with { GoalCompleteEvidence = Evidence("goal-complete") };
        }

        if (from == "WAITING" && target == "READY" && !leavingOutcomeReconciliation)
        {
            context = context with { ConditionClearedEvidence = Evidence("condition-cleared") };
        }

        if (leavingOutcomeReconciliation)
        {
            var disposition = target switch
            {
                "READY" => ReconciliationDisposition.SafeFurtherExecution,
                "SUCCEEDED" => ReconciliationDisposition.ConfirmedPreviousSuccess,
                "FAILED" => ReconciliationDisposition.TerminalUnrecoverableResult,
                _ => null,
            };
            if (disposition is not null)
            {
                context = context with
                {
                    ReconciliationDisposition = new ReconciliationDispositionEvidence(disposition, Evidence("disposition")),
                };
            }
        }

        return context;
    }

    /// <summary>A context with every optional member populated, used to prove a rejection is not caused by missing context.</summary>
    public static TransitionContext RichContext() => new()
    {
        Timestamp = new Timestamp(200),
        Cause = Evidence("rich-cause"),
        ControlAuthorization = Evidence("rich-authorization"),
        Executor = Executor("rich-executor"),
        NewExecutionAttemptId = Attempt("rich-attempt"),
        AttemptTermination = AttemptTerminationReason.Completed,
        WaitReason = WaitReason.Approval,
        SafeBoundaryEvidence = Evidence("rich-safe-boundary"),
        ConditionClearedEvidence = Evidence("rich-condition-cleared"),
        GoalCompleteEvidence = Evidence("rich-goal-complete"),
        HandoffRecord = Evidence("rich-handoff"),
        ReconciliationDisposition = new ReconciliationDispositionEvidence(
            ReconciliationDisposition.SafeFurtherExecution, Evidence("rich-disposition")),
    };

    /// <summary>Each optional context member with a way to test for it and to remove it.</summary>
    public static readonly (string Name, Func<TransitionContext, bool> Has, Func<TransitionContext, TransitionContext> Remove)[] ContextFields =
    [
        ("Timestamp", c => c.Timestamp is not null, c => c with { Timestamp = null }),
        ("Cause", c => c.Cause is not null, c => c with { Cause = null }),
        ("ControlAuthorization", c => c.ControlAuthorization is not null, c => c with { ControlAuthorization = null }),
        ("Executor", c => c.Executor is not null, c => c with { Executor = null }),
        ("NewExecutionAttemptId", c => c.NewExecutionAttemptId is not null, c => c with { NewExecutionAttemptId = null }),
        ("AttemptTermination", c => c.AttemptTermination is not null, c => c with { AttemptTermination = null }),
        ("WaitReason", c => c.WaitReason is not null, c => c with { WaitReason = null }),
        ("SafeBoundaryEvidence", c => c.SafeBoundaryEvidence is not null, c => c with { SafeBoundaryEvidence = null }),
        ("ConditionClearedEvidence", c => c.ConditionClearedEvidence is not null, c => c with { ConditionClearedEvidence = null }),
        ("GoalCompleteEvidence", c => c.GoalCompleteEvidence is not null, c => c with { GoalCompleteEvidence = null }),
        ("HandoffRecord", c => c.HandoffRecord is not null, c => c with { HandoffRecord = null }),
        ("ReconciliationDisposition", c => c.ReconciliationDisposition is not null, c => c with { ReconciliationDisposition = null }),
    ];

    /// <summary>Every type that appears in the public members of a type (properties, method returns and parameters), flattened through generics and arrays.</summary>
    public static IEnumerable<Type> MemberTypes(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var found = new List<Type>();
        found.AddRange(type.GetProperties(all).Select(p => p.PropertyType));
        foreach (var method in type.GetMethods(all).Where(m => !m.IsSpecialName || m.Name.StartsWith("get_", StringComparison.Ordinal)))
        {
            found.Add(method.ReturnType);
            found.AddRange(method.GetParameters().Select(p => p.ParameterType));
        }

        return found.SelectMany(Flatten);

        static IEnumerable<Type> Flatten(Type t)
        {
            yield return t;
            if (t.IsGenericType)
            {
                foreach (var argument in t.GetGenericArguments().SelectMany(Flatten))
                {
                    yield return argument;
                }
            }

            if (t.HasElementType)
            {
                foreach (var element in Flatten(t.GetElementType()!))
                {
                    yield return element;
                }
            }
        }
    }
}
