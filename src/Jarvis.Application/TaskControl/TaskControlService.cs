using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.TaskControl;

/// <summary>
/// The first application workflow: PAUSE, RESUME and CANCEL of a Task. It builds Core's transition context itself (time from the
/// Clock, authorization only from the Policy Decision Port, safe-boundary evidence only from the boundary port) and fails closed:
/// without a durable Audit Intent, an ALLOW decision and an accepted Core decision, no Task state is stored. It never retries and
/// never rolls back a committed change. Every durable Audit Intent is followed by a completion or an Audit Gap Incident attempt.
/// </summary>
public sealed class TaskControlService(
    ITaskRepository repository,
    IClock clock,
    IPolicyDecisionPort policy,
    IAuditPort audit,
    ITaskControlBoundaryPort boundary,
    IIdentityGenerator identities,
    EventPublicationCoordinator events,
    EnvironmentReference environment)
{
    public async Task<TaskControlResult> ExecuteAsync(TaskControlRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = request.Command switch
        {
            ControlCommand.Pause => TaskState.Paused,
            ControlCommand.Resume => TaskState.Ready,
            ControlCommand.Cancel => TaskState.Cancelled,
            _ => throw new ArgumentOutOfRangeException(nameof(request), "Undefined control command."),
        };

        // 1. Load the Task and its revision.
        if (await repository.LoadAsync(request.TaskId, cancellationToken) is not TaskLoaded loaded)
        {
            return new TaskControlResult.TaskNotFound(request.TaskId);
        }

        // 2-4. Time, then a durable Audit Intent. Without one, nothing else happens and there is nothing to close.
        var now = clock.Now();
        var intent = await audit.RecordIntentAsync(
            new AuditIntent(request.TaskId, request.Command, request.Actor, request.InitiatingPrincipal, now), cancellationToken);
        if (intent is not AuditIntentResult.Recorded recorded)
        {
            return new TaskControlResult.AuditUnavailableBeforeMutation();
        }

        var intentRef = recorded.Reference;
        var state = loaded.Snapshot.State;

        // 5-8. Policy. Anything but ALLOW means no mutation.
        var decision = await policy.DecideTaskControlAsync(
            new TaskControlPolicyRequest(request.TaskId, request.Command, state, request.Actor, request.InitiatingPrincipal, intentRef),
            cancellationToken);
        if (decision is not PolicyDecision.Allow allow)
        {
            return decision is PolicyDecision.Deny
                ? await Close(intentRef, request, TaskControlAuditOutcome.PolicyDenied, new TaskControlResult.PolicyDenied(), cancellationToken)
                : await Close(intentRef, request, TaskControlAuditOutcome.PolicyUnavailable, new TaskControlResult.PolicyUnavailable(), cancellationToken);
        }

        // 9. RESUME means exactly PAUSED to READY; Core cannot tell it from other transitions into READY.
        if (request.Command == ControlCommand.Resume && !ReferenceEquals(state, TaskState.Paused))
        {
            return await Close(intentRef, request, TaskControlAuditOutcome.CommandNotApplicable, new TaskControlResult.CommandNotApplicable(state), cancellationToken);
        }

        // 10. Pausing a RUNNING Task needs trusted confirmation that its attempt reached the safe boundary.
        var leavingRunning = ReferenceEquals(state, TaskState.Running);
        EvidenceReference? safeBoundary = null;
        if (leavingRunning && request.Command == ControlCommand.Pause)
        {
            var confirmed = await boundary.ConfirmSafePauseBoundaryAsync(request.TaskId, loaded.Snapshot.ActiveAttempt!, cancellationToken);
            switch (confirmed)
            {
                case SafePauseBoundaryResult.Reached reached:
                    safeBoundary = reached.Evidence;
                    break;
                case SafePauseBoundaryResult.NotReached:
                    return await Close(intentRef, request, TaskControlAuditOutcome.SafeBoundaryNotReached, new TaskControlResult.SafeBoundaryNotReached(), cancellationToken);
                default:
                    return await Close(intentRef, request, TaskControlAuditOutcome.SafeBoundaryUnavailable, new TaskControlResult.SafeBoundaryUnavailable(), cancellationToken);
            }
        }

        var context = new TransitionContext
        {
            Timestamp = now,
            ControlAuthorization = allow.Authorization,
            Cause = request.Command == ControlCommand.Cancel ? intentRef : null,
            SafeBoundaryEvidence = safeBoundary,
            AttemptTermination = !leavingRunning ? null
                : request.Command == ControlCommand.Pause ? AttemptTerminationReason.Paused
                : request.Command == ControlCommand.Cancel ? AttemptTerminationReason.Cancelled
                : null,
        };

        // 11. Core rejection: nothing is stored.
        var decided = TaskLifecycle.Decide(loaded.Snapshot, target, context);
        if (decided is not TransitionAccepted accepted)
        {
            return await Close(intentRef, request, TaskControlAuditOutcome.CoreRejected, new TaskControlResult.CoreRejected(((TransitionRejected)decided).Violations), cancellationToken);
        }

        // 12-13. Save at the revision that was read. A conflict is reported, never retried.
        var saved = await repository.SaveAsync(accepted.Result, loaded.Revision, cancellationToken);
        if (saved is not TaskSaved ok)
        {
            return await Close(intentRef, request, TaskControlAuditOutcome.RepositoryConflict, new TaskControlResult.RepositoryConflict(), cancellationToken);
        }

        // 14. The change is committed and stays committed whatever happens to the audit trail or to publication.
        var auditStatus = await RecordClosure(intentRef, request, TaskControlAuditOutcome.Applied, cancellationToken);

        // 15. Only now, after the save and the audit handling, are the Core facts of the committed change published. Audit and
        // publication outcomes are independent: either can fail without affecting the other or the Task.
        var publishContext = new FactPublicationContext(
            request.Actor, request.InitiatingPrincipal, request.Correlation ?? identities.NewCorrelationId(), request.Causation, environment);
        var publication = await events.PublishFactsAsync(accepted.Facts, publishContext, cancellationToken);

        var applied = new TaskControlResult.Applied(accepted.Result, ok.NewRevision, accepted.Facts) { Publication = publication };
        return auditStatus switch
        {
            TaskControlAuditStatus.Closed => applied,
            TaskControlAuditStatus.GapRecorded => new TaskControlResult.AppliedWithAuditGap(applied) { Audit = auditStatus, Publication = publication },
            _ => new TaskControlResult.AppliedWithUnrecordedAuditGap(applied) { Audit = auditStatus, Publication = publication },
        };
    }

    // Closes the intent for an outcome in which nothing was committed. The business result is preserved; the audit status is added.
    private async Task<TaskControlResult> Close(
        EvidenceReference intent,
        TaskControlRequest request,
        TaskControlAuditOutcome outcome,
        TaskControlResult result,
        CancellationToken cancellationToken) =>
        result with { Audit = await RecordClosure(intent, request, outcome, cancellationToken) };

    // Completion evidence, or else an Audit Gap Incident. Every durable intent goes through here exactly once.
    private async Task<TaskControlAuditStatus> RecordClosure(
        EvidenceReference intent,
        TaskControlRequest request,
        TaskControlAuditOutcome outcome,
        CancellationToken cancellationToken)
    {
        var completion = await audit.RecordCompletionAsync(
            new AuditCompletionEvidence(intent, request.TaskId, request.Command, outcome, clock.Now()), cancellationToken);
        if (completion is AuditRecordResult.Recorded)
        {
            return TaskControlAuditStatus.Closed;
        }

        var gap = await audit.RecordGapIncidentAsync(
            new AuditGapIncident(intent, request.TaskId, request.Command, clock.Now()), cancellationToken);
        return gap is AuditRecordResult.Recorded ? TaskControlAuditStatus.GapRecorded : TaskControlAuditStatus.GapUnrecorded;
    }
}
