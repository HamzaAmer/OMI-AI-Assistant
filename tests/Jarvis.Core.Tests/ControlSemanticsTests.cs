using Jarvis.Core.Lifecycle;

namespace Jarvis.Core.Tests;

/// <summary>PAUSE / RESUME / CANCEL context rules and the RUNNING to PAUSED safe-boundary rules.</summary>
public sealed class ControlSemanticsTests
{
    public static TheoryData<string, string, string> ControlTransitions()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var t in TaskLifecycle.CanonicalTransitions)
        {
            var command = TaskLifecycle.ControlCommandFor(t.From, t.To);
            if (command is not null)
            {
                data.Add(t.From.Name, t.To.Name, command.Value.ToString());
            }
        }

        return data;
    }

    private static string[] Pairs(ControlCommand command) =>
        [.. TaskLifecycle.CanonicalTransitions
            .Where(t => TaskLifecycle.ControlCommandFor(t.From, t.To) == command)
            .Select(t => $"{t.From}>{t.To}")];

    [Fact]
    public void Control_commands_map_to_exactly_the_frozen_transitions()
    {
        Assert.Equal(["READY>PAUSED", "RUNNING>PAUSED", "WAITING>PAUSED"], Pairs(ControlCommand.Pause));
        Assert.Equal(["PAUSED>READY"], Pairs(ControlCommand.Resume));
        Assert.Equal(
            ["CREATED>CANCELLED", "READY>CANCELLED", "RUNNING>CANCELLED", "WAITING>CANCELLED", "PAUSED>CANCELLED"],
            Pairs(ControlCommand.Cancel));
    }

    [Theory]
    [MemberData(nameof(ControlTransitions))]
    public void A_control_command_without_authorization_context_is_rejected(string fromName, string toName, string command)
    {
        var snapshot = Fixtures.Snapshot(Fixtures.State(fromName));
        var to = Fixtures.State(toName);
        var context = Fixtures.ValidContext(snapshot, to) with { ControlAuthorization = null };

        Fixtures.AssertRejected(
            Fixtures.Decide(snapshot, to, context),
            ViolationCategory.MissingControlEvidence,
            $"control.{command.ToLowerInvariant()}.authorization.missing");
        Assert.Same(Fixtures.State(fromName), snapshot.State);
    }

    [Theory]
    [MemberData(nameof(ControlTransitions))]
    public void A_control_command_with_authorization_context_is_accepted(string fromName, string toName, string command)
    {
        var snapshot = Fixtures.Snapshot(Fixtures.State(fromName));
        var to = Fixtures.State(toName);
        var context = Fixtures.ValidContext(snapshot, to);

        Assert.NotNull(context.ControlAuthorization);
        Assert.Equal(command, TaskLifecycle.ControlCommandFor(snapshot.State, to)!.Value.ToString());
        Fixtures.AssertAccepted(Fixtures.Decide(snapshot, to, context));
    }

    [Fact]
    public void Other_transitions_do_not_require_authorization_evidence_merely_as_transitions()
    {
        var others = TaskLifecycle.CanonicalTransitions.Where(t => TaskLifecycle.ControlCommandFor(t.From, t.To) is null).ToList();
        Assert.Equal(21 - 3 - 1 - 5, others.Count);

        foreach (var t in others)
        {
            var snapshot = Fixtures.Snapshot(t.From);
            var context = Fixtures.ValidContext(snapshot, t.To);
            Assert.Null(context.ControlAuthorization);
            Fixtures.AssertAccepted(Fixtures.Decide(snapshot, t.To, context));
        }
    }

    [Fact]
    public void Ready_to_running_neither_needs_nor_grants_authority_for_protected_actions()
    {
        var ready = Fixtures.Snapshot(TaskState.Ready);
        var context = Fixtures.ValidContext(ready, TaskState.Running);
        Assert.Null(context.ControlAuthorization);

        var accepted = Fixtures.AssertAccepted(Fixtures.Decide(ready, TaskState.Running, context));

        // The decision carries state only: no permission, authorization outcome or policy decision.
        var decisionMembers = typeof(TransitionAccepted).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        // State, time and the Core facts of the change; no permission, authorization outcome or policy decision.
        Assert.Equal(["Facts", "From", "IsAccepted", "OccurredAt", "Result", "To"], decisionMembers);
        var snapshotMembers = typeof(TaskSnapshot).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["ActiveAttempt", "EndedAttempts", "Executor", "Id", "State", "WaitReason"], snapshotMembers);
        Assert.Same(TaskState.Running, accepted.Result.State);
    }

    [Fact]
    public void Core_only_checks_presence_of_control_context_it_does_not_judge_its_content()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var cancel = Fixtures.ValidContext(running, TaskState.Cancelled);

        // Any non-empty reference is enough: Core is neither PDP nor PEP.
        foreach (var reference in new[] { "allow", "deny", "anything", "x" })
        {
            Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Cancelled,
                cancel with { ControlAuthorization = Fixtures.Evidence(reference) }));
        }
    }

    [Fact]
    public void Running_to_paused_succeeds_with_boundary_evidence_and_releases_the_executor()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var context = Fixtures.ValidContext(running, TaskState.Paused);

        var accepted = Fixtures.AssertAccepted(Fixtures.Decide(running, TaskState.Paused, context));

        Assert.Same(TaskState.Paused, accepted.Result.State);
        Assert.Null(accepted.Result.Executor);
        Assert.Null(accepted.Result.ActiveAttempt);
        Assert.Null(accepted.Result.WaitReason);
        Assert.Contains(running.ActiveAttempt!, accepted.Result.EndedAttempts.Select(ended => ended.Id));
        Assert.Same(AttemptTerminationReason.Paused, accepted.Result.EndedAttempts[^1].Termination);
    }

    [Fact]
    public void Running_to_paused_without_safe_boundary_evidence_is_rejected_and_the_task_stays_running()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var context = Fixtures.ValidContext(running, TaskState.Paused) with { SafeBoundaryEvidence = null };

        Fixtures.AssertRejected(
            Fixtures.Decide(running, TaskState.Paused, context),
            ViolationCategory.MissingControlEvidence,
            "pause.safeBoundary.missing");
        Assert.Same(TaskState.Running, running.State);
        Assert.NotNull(running.Executor);
        Assert.NotNull(running.ActiveAttempt);
    }

    [Fact]
    public void Running_to_paused_without_attempt_termination_evidence_is_rejected()
    {
        var running = Fixtures.Snapshot(TaskState.Running);
        var context = Fixtures.ValidContext(running, TaskState.Paused) with { AttemptTermination = null };

        Fixtures.AssertRejected(
            Fixtures.Decide(running, TaskState.Paused, context),
            ViolationCategory.MissingControlEvidence,
            "pause.attemptTermination.missing");
    }

    [Fact]
    public void Running_to_paused_with_the_wrong_termination_reason_is_rejected()
    {
        var running = Fixtures.Snapshot(TaskState.Running);

        foreach (var wrong in AttemptTerminationReason.All.Where(reason => !ReferenceEquals(reason, AttemptTerminationReason.Paused)))
        {
            var context = Fixtures.ValidContext(running, TaskState.Paused) with { AttemptTermination = wrong };
            Fixtures.AssertRejected(
                Fixtures.Decide(running, TaskState.Paused, context),
                ViolationCategory.MissingControlEvidence,
                "pause.attemptTermination.mismatch");
        }
    }

    [Fact]
    public void A_pending_pause_request_creates_no_state_and_running_continues_until_boundary_evidence_arrives()
    {
        // Core has no pending-pause representation: a snapshot has no such member,
        // and a request without boundary evidence leaves the Task RUNNING.
        Assert.DoesNotContain(typeof(TaskSnapshot).GetProperties(), p => p.Name.Contains("Pause", StringComparison.OrdinalIgnoreCase));

        var running = Fixtures.Snapshot(TaskState.Running);
        var pendingOnly = new TransitionContext
        {
            Timestamp = new Timestamp(1),
            ControlAuthorization = Fixtures.Evidence("authorization"),
        };

        var rejected = Fixtures.AssertRejected(
            Fixtures.Decide(running, TaskState.Paused, pendingOnly),
            ViolationCategory.MissingControlEvidence);
        Assert.Contains(rejected.Violations, v => v.Rule == "pause.safeBoundary.missing");
        Assert.Same(TaskState.Running, running.State);
    }

    [Fact]
    public void Resume_returns_to_ready_never_directly_to_running()
    {
        var paused = Fixtures.Snapshot(TaskState.Paused);
        Fixtures.AssertAccepted(Fixtures.Decide(paused, TaskState.Ready, Fixtures.ValidContext(paused, TaskState.Ready)));
        Fixtures.AssertRejected(Fixtures.Decide(paused, TaskState.Running, Fixtures.RichContext()), ViolationCategory.NonCanonicalTransition);

        var waiting = Fixtures.Snapshot(TaskState.Waiting);
        Fixtures.AssertRejected(Fixtures.Decide(waiting, TaskState.Running, Fixtures.RichContext()), ViolationCategory.NonCanonicalTransition);
    }

    [Fact]
    public void Cancellation_is_terminal()
    {
        foreach (var state in TaskState.All.Where(state => !state.IsTerminal))
        {
            var snapshot = Fixtures.Snapshot(state);
            var cancelled = Fixtures.AssertAccepted(
                Fixtures.Decide(snapshot, TaskState.Cancelled, Fixtures.ValidContext(snapshot, TaskState.Cancelled))).Result;

            foreach (var target in TaskState.All)
            {
                Fixtures.AssertRejected(
                    Fixtures.Decide(cancelled, target, Fixtures.RichContext()),
                    ViolationCategory.TerminalSource);
            }
        }
    }
}