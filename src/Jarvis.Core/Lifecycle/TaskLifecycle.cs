using Jarvis.Core.Reconciliation;
using Jarvis.Core.Facts;
using Jarvis.Core.Identity;

namespace Jarvis.Core.Lifecycle;

/// <summary>
/// The Core Task lifecycle decision engine.
/// Current Task + requested target + explicit context -> deterministic <see cref="TransitionDecision"/>.
/// Validate first, decide second: nothing is mutated, nothing is read from the environment, and no
/// I/O is performed. Core is neither the PDP nor the PEP: it only checks that the control context
/// Core's own rules require is present.
/// </summary>
public static class TaskLifecycle
{
    private static readonly TaskState Created = TaskState.Created;
    private static readonly TaskState Ready = TaskState.Ready;
    private static readonly TaskState Running = TaskState.Running;
    private static readonly TaskState Waiting = TaskState.Waiting;
    private static readonly TaskState Paused = TaskState.Paused;
    private static readonly TaskState Succeeded = TaskState.Succeeded;
    private static readonly TaskState Failed = TaskState.Failed;
    private static readonly TaskState Cancelled = TaskState.Cancelled;

    /// <summary>The single source of lifecycle truth: exactly the 21 canonical transitions.</summary>
    public static IReadOnlyList<TaskTransition> CanonicalTransitions { get; } =
    [
        new(Created, Ready), new(Created, Cancelled), new(Created, Failed),
        new(Ready, Running), new(Ready, Paused), new(Ready, Cancelled), new(Ready, Failed),
        new(Running, Ready), new(Running, Waiting), new(Running, Paused),
        new(Running, Succeeded), new(Running, Failed), new(Running, Cancelled),
        new(Waiting, Ready), new(Waiting, Paused), new(Waiting, Cancelled),
        new(Waiting, Failed), new(Waiting, Succeeded),
        new(Paused, Ready), new(Paused, Cancelled), new(Paused, Failed),
    ];

    private static readonly HashSet<(TaskState From, TaskState To)> CanonicalSet =
        [.. CanonicalTransitions.Select(t => (t.From, t.To))];

    public static bool IsCanonical(TaskState from, TaskState to) => CanonicalSet.Contains((from, to));

    /// <summary>The control command a transition represents, or null when it is not a control command.</summary>
    public static ControlCommand? ControlCommandFor(TaskState from, TaskState to)
    {
        if (ReferenceEquals(to, Paused))
        {
            return ControlCommand.Pause;
        }

        if (ReferenceEquals(to, Cancelled))
        {
            return ControlCommand.Cancel;
        }

        if (ReferenceEquals(from, Paused) && ReferenceEquals(to, Ready))
        {
            return ControlCommand.Resume;
        }

        return null;
    }

    public static TransitionDecision Decide(TaskSnapshot current, TaskState target, TransitionContext? context)
    {
        ArgumentNullException.ThrowIfNull(current);
        var ctx = context ?? TransitionContext.Empty;

        // 1. Input sanity: the supplied Task must itself satisfy Core invariants.
        var violations = new List<Violation>();
        current.CollectViolations(violations);
        if (violations.Count > 0)
        {
            return new TransitionRejected(violations);
        }

        // 2. The requested target must be a canonical state.
        if (!TaskState.IsCanonical(target))
        {
            return Reject(ViolationCategory.NonCanonicalTransition, "target.undefined");
        }

        var from = current.State;

        // 3. Terminal Tasks never leave, not even to themselves.
        if (from.IsTerminal)
        {
            return Reject(ViolationCategory.TerminalSource, "source.terminal");
        }

        // 4. The pair must be one of the 21 canonical transitions.
        if (!IsCanonical(from, target))
        {
            return Reject(ViolationCategory.NonCanonicalTransition, "transition.notCanonical");
        }

        // 5-8. Transition context, executor/attempt rules, reconciliation, control evidence.
        CheckContext(current, from, target, ctx, violations);
        CheckExecutorAndAttempt(current, from, target, ctx, violations);
        CheckReconciliation(current, from, target, ctx, violations);
        CheckControl(from, target, ctx, violations);
        if (violations.Count > 0)
        {
            return new TransitionRejected(violations);
        }

        // Timestamp presence was verified by CheckContext, so it is present here.
        var result = BuildResult(current, from, target, ctx);
        return new TransitionAccepted(from, target, result, ctx.Timestamp!.Value, BuildFacts(current, from, target, ctx, result));
    }

    private static TransitionRejected Reject(ViolationCategory category, string rule) =>
        new([new Violation(category, rule)]);

    private static void CheckContext(
        TaskSnapshot current, TaskState from, TaskState to, TransitionContext ctx, List<Violation> violations)
    {
        void Need(bool present, string rule)
        {
            if (!present)
            {
                violations.Add(new Violation(ViolationCategory.MissingOrMalformedContext, rule));
            }
        }

        var leavingOutcomeReconciliation =
            ReferenceEquals(from, Waiting) && current.WaitReason is { IsOutcomeReconciliation: true };

        Need(ctx.Timestamp is not null, "context.timestamp.missing");

        var needsCause = (ReferenceEquals(from, Created) && ReferenceEquals(to, Ready))
                         || ReferenceEquals(to, Cancelled)
                         || ReferenceEquals(to, Failed);
        if (needsCause)
        {
            Need(ctx.Cause is not null, "context.cause.missing");
        }

        // A goal-complete conclusion needs authoritative evidence; for an Outcome Reconciliation wait the
        // resolving disposition is that evidence (checked in CheckReconciliation).
        if (ReferenceEquals(to, Succeeded) && !leavingOutcomeReconciliation)
        {
            Need(ctx.GoalCompleteEvidence is not null, "context.goalComplete.missing");
        }

        if (ReferenceEquals(from, Running) && ReferenceEquals(to, Waiting))
        {
            Need(WaitReason.IsValid(ctx.WaitReason), "context.waitReason.missing");
        }

        // WAITING to READY for an ordinary reason needs that reason's condition-cleared evidence.
        if (ReferenceEquals(from, Waiting) && ReferenceEquals(to, Ready) && !leavingOutcomeReconciliation)
        {
            Need(ctx.ConditionClearedEvidence is not null, "context.conditionCleared.missing");
        }

        // An attempt termination describes why an active attempt ended; outside RUNNING there is none.
        if (!ReferenceEquals(from, Running) && ctx.AttemptTermination is not null)
        {
            Need(false, "context.attemptTermination.notApplicable");
        }

        // Leaving RUNNING ends the active attempt, so its termination must be supplied and must fit.
        // RUNNING to PAUSED is judged with the control evidence in CheckControl.
        if (ReferenceEquals(from, Running) && !ReferenceEquals(to, Paused))
        {
            var termination = ctx.AttemptTermination;
            Need(termination is not null, "context.attemptTermination.missing");
            if (termination is not null)
            {
                Need(AllowedTermination(to, termination), "context.attemptTermination.mismatch");
                if (ReferenceEquals(to, Ready) && ReferenceEquals(termination, AttemptTerminationReason.Handoff))
                {
                    Need(ctx.HandoffRecord is not null, "context.handoffRecord.missing");
                }
            }
        }
    }

    private static bool AllowedTermination(TaskState to, AttemptTerminationReason reason)
    {
        if (!AttemptTerminationReason.IsCanonical(reason))
        {
            return false;
        }

        if (ReferenceEquals(to, Ready))
        {
            return ReferenceEquals(reason, AttemptTerminationReason.Handoff)
                   || ReferenceEquals(reason, AttemptTerminationReason.RuntimeInterruption)
                   || ReferenceEquals(reason, AttemptTerminationReason.AttemptFailure);
        }

        if (ReferenceEquals(to, Waiting))
        {
            return ReferenceEquals(reason, AttemptTerminationReason.Waiting);
        }

        if (ReferenceEquals(to, Succeeded))
        {
            return ReferenceEquals(reason, AttemptTerminationReason.Completed);
        }

        if (ReferenceEquals(to, Cancelled))
        {
            return ReferenceEquals(reason, AttemptTerminationReason.Cancelled);
        }

        // FAILED is a Task-level conclusion reached because the attempt failed or was interrupted.
        // HANDOFF is only the RUNNING to READY flow; COMPLETED, WAITING, PAUSED and CANCELLED
        // describe other outcomes and contradict FAILED.
        if (ReferenceEquals(to, Failed))
        {
            return ReferenceEquals(reason, AttemptTerminationReason.AttemptFailure)
                   || ReferenceEquals(reason, AttemptTerminationReason.RuntimeInterruption);
        }

        return false;
    }

    private static void CheckExecutorAndAttempt(
        TaskSnapshot current, TaskState from, TaskState to, TransitionContext ctx, List<Violation> violations)
    {
        if (!ReferenceEquals(from, Ready) || !ReferenceEquals(to, Running))
        {
            return;
        }

        if (ctx.Executor is null)
        {
            violations.Add(new Violation(ViolationCategory.ExecutorAttemptRuleViolation, "enter.executor.missing"));
        }

        if (ctx.NewExecutionAttemptId is null)
        {
            violations.Add(new Violation(ViolationCategory.ExecutorAttemptRuleViolation, "enter.attempt.missing"));
        }
        else if (current.EndedAttempts.Any(ended => ended.Id.Equals(ctx.NewExecutionAttemptId)))
        {
            violations.Add(new Violation(ViolationCategory.ExecutorAttemptRuleViolation, "enter.attempt.duplicate"));
        }
    }

    private static void CheckReconciliation(
        TaskSnapshot current, TaskState from, TaskState to, TransitionContext ctx, List<Violation> violations)
    {
        var leavingOutcomeReconciliation =
            ReferenceEquals(from, Waiting) && current.WaitReason is { IsOutcomeReconciliation: true };
        if (!leavingOutcomeReconciliation
            || !(ReferenceEquals(to, Ready) || ReferenceEquals(to, Succeeded) || ReferenceEquals(to, Failed)))
        {
            return;
        }

        void Restrict(string rule) =>
            violations.Add(new Violation(ViolationCategory.ReconciliationRestriction, rule));

        var evidence = ctx.ReconciliationDisposition;
        if (evidence is null)
        {
            Restrict("reconciliation.disposition.missing");
            return;
        }

        if (!ReconciliationDisposition.IsCanonical(evidence.Disposition) || evidence.Reference is null)
        {
            Restrict("reconciliation.disposition.undefined");
            return;
        }

        if (!evidence.Disposition.IsResolving)
        {
            Restrict("reconciliation.disposition.unresolved");
            return;
        }

        var expected = ReferenceEquals(to, Ready)
            ? ReconciliationDisposition.SafeFurtherExecution
            : ReferenceEquals(to, Succeeded)
                ? ReconciliationDisposition.ConfirmedPreviousSuccess
                : ReconciliationDisposition.TerminalUnrecoverableResult;
        if (!ReferenceEquals(evidence.Disposition, expected))
        {
            Restrict("reconciliation.disposition.mismatch");
        }
    }

    private static void CheckControl(TaskState from, TaskState to, TransitionContext ctx, List<Violation> violations)
    {
        void Missing(string rule) =>
            violations.Add(new Violation(ViolationCategory.MissingControlEvidence, rule));

        var command = ControlCommandFor(from, to);
        if (command is not null && ctx.ControlAuthorization is null)
        {
            Missing($"control.{command.Value.ToString().ToLowerInvariant()}.authorization.missing");
        }

        if (ReferenceEquals(from, Running) && ReferenceEquals(to, Paused))
        {
            if (ctx.SafeBoundaryEvidence is null)
            {
                Missing("pause.safeBoundary.missing");
            }

            if (ctx.AttemptTermination is null)
            {
                Missing("pause.attemptTermination.missing");
            }
            else if (!ReferenceEquals(ctx.AttemptTermination, AttemptTerminationReason.Paused))
            {
                Missing("pause.attemptTermination.mismatch");
            }
        }
    }

    /// <summary>Creates a new Task in CREATED and the fact that it was created. The identity and time are supplied.</summary>
    public static CreatedTask Create(TaskId id, Timestamp createdAt)
    {
        ArgumentNullException.ThrowIfNull(id);
        return new CreatedTask(TaskSnapshot.NewTask(id), new TaskCreated(id, createdAt));
    }

    /// <summary>
    /// The Core facts of an accepted transition, in a fixed order: the ended attempt (and its handoff), the state change,
    /// the started attempt, then the control action.
    /// </summary>
    private static List<CoreFact> BuildFacts(TaskSnapshot current, TaskState from, TaskState to, TransitionContext ctx, TaskSnapshot result)
    {
        var at = ctx.Timestamp!.Value;
        var id = current.Id;
        var facts = new List<CoreFact>();

        if (ReferenceEquals(from, Running))
        {
            facts.Add(new ExecutionAttemptEnded(id, at, current.ActiveAttempt!, ctx.AttemptTermination!));
            if (ReferenceEquals(ctx.AttemptTermination, AttemptTerminationReason.Handoff))
            {
                facts.Add(new ExecutorHandoffRecorded(id, at, current.ActiveAttempt!, ctx.HandoffRecord!));
            }
        }

        facts.Add(new TaskStateChanged(id, at, from, to, result.WaitReason, ctx.Cause));

        if (ReferenceEquals(to, Running))
        {
            facts.Add(new ExecutionAttemptStarted(id, at, ctx.NewExecutionAttemptId!, ctx.Executor!));
        }

        if (ControlCommandFor(from, to) is { } command)
        {
            facts.Add(new ControlActionAccepted(id, at, command));
        }

        return facts;
    }

    private static TaskSnapshot BuildResult(TaskSnapshot current, TaskState from, TaskState to, TransitionContext ctx)
    {
        // Leaving RUNNING always ends the active attempt and releases the executor.
        var ended = ReferenceEquals(from, Running)
            ? [.. current.EndedAttempts, new EndedExecutionAttempt(current.ActiveAttempt!, ctx.AttemptTermination!)]
            : current.EndedAttempts;

        if (ReferenceEquals(to, Running))
        {
            return new TaskSnapshot(current.Id, to, null, ctx.Executor, ctx.NewExecutionAttemptId, ended);
        }

        if (ReferenceEquals(to, Waiting))
        {
            return new TaskSnapshot(current.Id, to, ctx.WaitReason, null, null, ended);
        }

        return new TaskSnapshot(current.Id, to, null, null, null, ended);
    }
}