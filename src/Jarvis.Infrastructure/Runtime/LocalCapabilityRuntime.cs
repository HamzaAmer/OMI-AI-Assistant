using System.ComponentModel;
using Jarvis.Application.Ports;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// The local Capability Runtime and final enforcement point (PEP) for the two protected capabilities. It does not trust the layers
/// above it: it checks again that the invocation is a known capability, that the authorization was really issued for exactly this Task
/// and invocation, and that the target passes the same guards the read-side tools use (a launchable, non-restricted catalog application
/// only; no PID, no path, no arguments; never JARVIS itself, a protected, shell or system process, or several separate instances).
///
/// Execution identity: OperationAttemptId is the key of a durable journal row written BEFORE the effect. Presenting the same attempt
/// again returns the recorded outcome; an attempt that started but never recorded a result is reported as Unknown Outcome. The effect
/// is never repeated by this runtime. This is not an exactly-once guarantee.
/// </summary>
public sealed class LocalCapabilityRuntime(
    IProcessOperations processes,
    ExecutionJournal journal,
    OwnerApprovalLedger ledger,
    int ownProcessId,
    IApplicationCatalog catalog) : ICapabilityRuntimePort
{
    public Task<CapabilityExecutionResult> ExecuteAsync(CapabilityExecutionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (journal.Find(request.AttemptId) is { } known)
        {
            return Task.FromResult(Replay(request.AttemptId, known));
        }

        // The "started" row is durable before anything happens. If another call already began this attempt, report its record.
        if (!journal.TryBegin(request.AttemptId, request.TaskId, request.OperationId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
        {
            return Task.FromResult(Replay(request.AttemptId, journal.Find(request.AttemptId)!));
        }

        var (result, evidence) = Perform(request);
        journal.Complete(request.AttemptId, result, evidence);
        return Task.FromResult<CapabilityExecutionResult>(new CapabilityExecutionResult.Outcome(result, evidence));
    }

    private static CapabilityExecutionResult Replay(OperationAttemptId attemptId, JournalEntry entry) =>
        entry is { State: ExecutionJournal.Completed, Result: { } result, Evidence: { } evidence }
            ? new CapabilityExecutionResult.Outcome(result, evidence)
            : new CapabilityExecutionResult.Outcome(
                ExecutionResult.Classified(FailureClass.UnknownOutcome, externalEffect: ExternalEffectStatus.Create("unconfirmed")),
                EvidenceReference.Create($"execution-journal:started-without-result:{attemptId.Value}"));

    private (ExecutionResult Result, EvidenceReference Evidence) Perform(CapabilityExecutionRequest request)
    {
        var evidence = EvidenceReference.Create($"execution-journal:{request.AttemptId.Value}");
        if (request.Invocation is not LocalCapabilityInvocation invocation || !Enum.IsDefined(invocation.Kind))
        {
            return (Refused(), evidence);
        }

        if (!ledger.Verify(request.Authorization, request.TaskId, invocation))
        {
            return (Refused(), evidence);
        }

        switch (invocation.Kind)
        {
            case LocalCapabilityKind.OpenInstalledApplication:
                return (Open(invocation), evidence);
            case LocalCapabilityKind.TerminateProcess:
                return (Terminate(invocation), evidence);
            default:
                return (Refused(), evidence);
        }
    }

    private ExecutionResult Open(LocalCapabilityInvocation invocation)
    {
        // The launch target is read from the trusted catalog again, here at the enforcement point. Nothing from the model reaches it.
        if (catalog.ById(invocation.Name) is not { Restricted: false } app)
        {
            return Refused();
        }

        try
        {
            processes.Start(app.LaunchTarget);
            return ExecutionResult.Success(externalEffect: ExternalEffectStatus.Create("application-started"));
        }
        catch (Exception failure) when (failure is Win32Exception or FileNotFoundException)
        {
            // The system reported it could not start the program, so nothing was started.
            return ExecutionResult.Classified(FailureClass.TransientFailure, externalEffect: ExternalEffectStatus.Create("not-started"));
        }
    }

    private ExecutionResult Terminate(LocalCapabilityInvocation invocation)
    {
        var snapshot = processes.Snapshot();
        var check = TerminationGuard.Check(invocation.Name, snapshot, ownProcessId, catalog);
        if (check.Target is null)
        {
            return check.NotRunning
                ? ExecutionResult.Classified(FailureClass.PermanentFailure, externalEffect: ExternalEffectStatus.Create("no-effect"))
                : Refused();
        }

        // The main process is closed first and decides the outcome; an exception here propagates: the effect may or may not have
        // happened, which the Application treats as Unknown Outcome. Its remaining same-named helper processes are closed best effort.
        var closed = processes.Terminate(check.Target.Pid);
        foreach (var helper in check.Targets.Skip(1))
        {
            try
            {
                processes.Terminate(helper.Pid);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                // The main process is already handled; a helper that is gone or refuses changes nothing.
            }
        }

        return closed
            ? ExecutionResult.Success(externalEffect: ExternalEffectStatus.Create("process-terminated"))
            : ExecutionResult.Classified(FailureClass.UnknownOutcome, externalEffect: ExternalEffectStatus.Create("unconfirmed"));
    }

    private static ExecutionResult Refused() =>
        ExecutionResult.Classified(FailureClass.PolicyFailure, externalEffect: ExternalEffectStatus.Create("no-effect"));
}
