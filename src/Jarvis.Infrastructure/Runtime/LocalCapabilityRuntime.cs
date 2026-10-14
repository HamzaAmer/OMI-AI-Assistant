using System.ComponentModel;
using Jarvis.Application.Ports;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Control;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.SystemControl;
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
    IApplicationCatalog catalog,
    DesktopControl? desktopControl = null,
    ISystemBackend? systemBackend = null,
    ComputerControl? computerControl = null,
    ControlSuite? controlSuite = null) : ICapabilityRuntimePort
{
    private readonly ISystemBackend _system = systemBackend ?? WindowsSystemBackend.Default;
    private readonly DesktopControl _desktop = desktopControl ?? DesktopControl.Default;
    private readonly ComputerControl _computer = computerControl ?? ComputerControl.Default;
    private readonly ActionClassifier _classifier = new(catalog, desktopControl ?? DesktopControl.Default, computerControl, controlSuite);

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

        var (result, evidence) = Perform(request, cancellationToken);
        journal.Complete(request.AttemptId, result, evidence);
        return Task.FromResult<CapabilityExecutionResult>(new CapabilityExecutionResult.Outcome(result, evidence));
    }

    private static CapabilityExecutionResult Replay(OperationAttemptId attemptId, JournalEntry entry) =>
        entry is { State: ExecutionJournal.Completed, Result: { } result, Evidence: { } evidence }
            ? new CapabilityExecutionResult.Outcome(result, evidence)
            : new CapabilityExecutionResult.Outcome(
                ExecutionResult.Classified(FailureClass.UnknownOutcome, externalEffect: ExternalEffectStatus.Create("unconfirmed")),
                EvidenceReference.Create($"execution-journal:started-without-result:{attemptId.Value}"));

    private (ExecutionResult Result, EvidenceReference Evidence) Perform(CapabilityExecutionRequest request, CancellationToken cancellationToken)
    {
        var evidence = EvidenceReference.Create($"execution-journal:{request.AttemptId.Value}");
        if (request.Invocation is not LocalCapabilityInvocation invocation || !Enum.IsDefined(invocation.Kind))
        {
            return (Refused(), evidence);
        }

        // The class is decided once more here, at the enforcement point, from the live catalog and desktop: nothing remembered is reused.
        _desktop.InvalidateElements();
        var verdict = _classifier.Classify(invocation);
        if (verdict.Class == ActionClass.Deny || !ledger.Verify(request.Authorization, request.TaskId, invocation, verdict.Class == ActionClass.LowRisk))
        {
            return (Refused(), evidence);
        }

        switch (invocation.Kind)
        {
            case LocalCapabilityKind.OpenInstalledApplication:
                return (Open(invocation), evidence);
            case LocalCapabilityKind.TerminateProcess:
                return (Terminate(invocation), evidence);
            case LocalCapabilityKind.FocusWindow:
                return (Window(_desktop.Focus(invocation.Name), "window-focused"), evidence);
            case LocalCapabilityKind.MinimizeWindow:
                return (Window(_desktop.Minimize(invocation.Name), "window-minimized"), evidence);
            case LocalCapabilityKind.MaximizeWindow:
                return (Window(_desktop.Maximize(invocation.Name), "window-maximized"), evidence);
            case LocalCapabilityKind.RestoreWindow:
                return (Window(_desktop.Restore(invocation.Name), "window-restored"), evidence);
            case LocalCapabilityKind.CloseWindow:
                return (Window(_desktop.Close(invocation.Name), "window-closed"), evidence);
            case LocalCapabilityKind.CloseAllWindows:
                return invocation.ApplicationAndCount is { } all
                    ? (Window(_desktop.CloseAll(all.Application, all.Count), "windows-closed"), evidence)
                    : (Refused(), evidence);
            case LocalCapabilityKind.InvokeUiElement:
                return _desktop.ResolveElement(invocation.Name) is ElementResolution.Found found && found.Element.PrimaryOperation is { } operation
                    ? (Window(_desktop.Operate(invocation.Name, operation, null), "ui-operated"), evidence)
                    : (Refused(), evidence);
            case LocalCapabilityKind.SetUiText:
                return (Window(_desktop.Operate(invocation.ElementPart, UiOperation.SetText, invocation.TextPart), "ui-text-set"), evidence);
            case LocalCapabilityKind.ScrollUi:
                return invocation.TextPart == "into-view"
                    ? (Window(_desktop.Operate(invocation.ElementPart, UiOperation.ScrollIntoView, null), "ui-scrolled"), evidence)
                    : (Window(_desktop.Operate(invocation.ElementPart, UiOperation.Scroll, invocation.TextPart), "ui-scrolled"), evidence);
            case LocalCapabilityKind.SetUiRange:
                return (Window(_desktop.Operate(invocation.ElementPart, UiOperation.SetRange, invocation.TextPart), "ui-range-set"), evidence);
            case LocalCapabilityKind.SystemControl:
                return SystemAction.TryParse(invocation.Name) is { } system ? (RunSystem(system), evidence) : (Refused(), evidence);
            case LocalCapabilityKind.ComputerControl:
                return ComputerAction.TryParse(invocation.Name) is { } computerAction
                    ? (RunComputer(computerAction, request.OperationId.Value, cancellationToken), evidence)
                    : (Refused(), evidence);
            case LocalCapabilityKind.ControlExpansion:
                return ControlAction.TryParse(invocation.Name) is { } expanded && controlSuite is not null
                    ? (RunControl(expanded, request.OperationId.Value, cancellationToken), evidence)
                    : (Refused(), evidence);
            default:
                return (Refused(), evidence);
        }
    }

    /// <summary>
    /// Runs one typed control action through its backend and maps exactly what happened. An unexpected failure after the effect may have
    /// begun is an Unknown Outcome (recorded, never retried blindly), not a plain failure. The detail goes back by operation id.
    /// </summary>
    private ExecutionResult RunControl(ControlAction action, string operationId, CancellationToken cancellationToken)
    {
        var backend = controlSuite!.Backend(action.Domain);
        if (backend is null)
        {
            controlSuite.Results.Put(operationId, ControlResult.Fail("هذه الميزة غير متاحة على هذا الجهاز."));
            return ExecutionResult.Classified(FailureClass.PermanentFailure, externalEffect: ExternalEffectStatus.Create("no-effect"));
        }

        ControlResult result;
        try
        {
            // The backends are asynchronous; the runtime port is not. Run them on the pool so no caller context can be blocked.
            result = Task.Run(() => backend.ExecuteAsync(action, cancellationToken), CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            controlSuite.Results.Put(operationId, ControlResult.Maybe("قد تكون العملية نُفّذت؛ لم أستطع التأكد."));
            return ExecutionResult.Classified(FailureClass.UnknownOutcome, externalEffect: ExternalEffectStatus.Create("unconfirmed"));
        }

        controlSuite.Results.Put(operationId, result);
        if (result.Unknown)
        {
            return ExecutionResult.Classified(FailureClass.UnknownOutcome, externalEffect: ExternalEffectStatus.Create("unconfirmed"));
        }

        return result.Success
            ? ExecutionResult.Success(externalEffect: ExternalEffectStatus.Create("control-changed"))
            : ExecutionResult.Classified(FailureClass.PermanentFailure, externalEffect: ExternalEffectStatus.Create("no-effect"));
    }

    /// <summary>
    /// Runs one typed system action and reports only what really happened: a refusal or an unsupported device is a failure, never a
    /// success. Nothing here takes a command line, a path or a query.
    /// </summary>
    private ExecutionResult RunSystem(SystemAction action)
    {
        var result = action.Operation switch
        {
            SystemOperation.VolumeSet => _system.SetVolume(action.Amount),
            SystemOperation.VolumeChange => _system.GetAudio() is { } audio ? _system.SetVolume(Math.Clamp(audio.Percent + action.Amount, 0, 100)) : SystemResult.NotSupported,
            SystemOperation.Mute => _system.SetMuted(true),
            SystemOperation.Unmute => _system.SetMuted(false),
            SystemOperation.BrightnessSet => _system.SetBrightness(action.Amount),
            SystemOperation.BrightnessChange => _system.GetBrightness() is { Supported: true } light
                ? _system.SetBrightness(Math.Clamp(light.Percent + action.Amount, 0, 100))
                : SystemResult.NotSupported,
            SystemOperation.WifiOn => _system.SetRadioAsync(true, true).GetAwaiter().GetResult(),
            SystemOperation.WifiOff => _system.SetRadioAsync(true, false).GetAwaiter().GetResult(),
            SystemOperation.BluetoothOn => _system.SetRadioAsync(false, true).GetAwaiter().GetResult(),
            SystemOperation.BluetoothOff => _system.SetRadioAsync(false, false).GetAwaiter().GetResult(),
            SystemOperation.ClipboardSet => _system.WriteClipboard(action.Text),
            SystemOperation.ClipboardClear => _system.ClearClipboard(),
            SystemOperation.Notify => _system.ShowNotification(action.Title, action.Text),
            SystemOperation.Lock => _system.Power(PowerKind.Lock),
            SystemOperation.Sleep => _system.Power(PowerKind.Sleep),
            SystemOperation.Hibernate => _system.Power(PowerKind.Hibernate),
            SystemOperation.Restart => _system.Power(PowerKind.Restart),
            _ => _system.Power(PowerKind.Shutdown),
        };
        return result == SystemResult.Done
            ? ExecutionResult.Success(externalEffect: ExternalEffectStatus.Create("system-changed"))
            : ExecutionResult.Classified(FailureClass.PermanentFailure, externalEffect: ExternalEffectStatus.Create("no-effect"));
    }

    /// <summary>
    /// Runs one typed computer action and maps exactly what happened. The detail (counts, a partial result, a plain reason) is handed to
    /// the bridge by operation id; the Application only sees the class: done, nothing changed, or unknown.
    /// </summary>
    private ExecutionResult RunComputer(ComputerAction action, string operationId, CancellationToken cancellationToken)
    {
        ComputerOutcome outcome;
        try
        {
            var context = new ComputerExecutionContext(catalog, id => ComputerControl.HandleOf(_desktop, id), _computer.Delivery);
            outcome = _computer.Operations.Execute(action, context, cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // Something unexpected happened after the effect may have begun: it is reported as unknown, never as a plain failure.
            _computer.Results.Put(operationId, new ComputerOutcome(ComputerStatus.Unknown, "قد تكون العملية نُفّذت جزئياً أو كلياً؛ لم أستطع التأكد."));
            return ExecutionResult.Classified(FailureClass.UnknownOutcome, externalEffect: ExternalEffectStatus.Create("unconfirmed"));
        }

        _computer.Results.Put(operationId, outcome);
        return outcome.Status switch
        {
            ComputerStatus.Done => ExecutionResult.Success(externalEffect: ExternalEffectStatus.Create("computer-changed")),
            ComputerStatus.Unknown => ExecutionResult.Classified(FailureClass.UnknownOutcome, externalEffect: ExternalEffectStatus.Create("unconfirmed")),
            ComputerStatus.Partial => ExecutionResult.Classified(FailureClass.PermanentFailure, externalEffect: ExternalEffectStatus.Create("partial")),
            ComputerStatus.Refused => Refused(),
            _ => ExecutionResult.Classified(FailureClass.PermanentFailure, externalEffect: ExternalEffectStatus.Create("no-effect")),
        };
    }

    /// <summary>Maps what the desktop did to the Application's execution result. Every outcome here is a known one: nothing is guessed.</summary>
    private static ExecutionResult Window(DesktopOutcome outcome, string effect) => outcome switch
    {
        DesktopOutcome.Done => ExecutionResult.Success(externalEffect: ExternalEffectStatus.Create(effect)),
        DesktopOutcome.StillOpen => ExecutionResult.Classified(FailureClass.PermanentFailure, externalEffect: ExternalEffectStatus.Create("close-requested-still-open")),
        DesktopOutcome.TargetGone or DesktopOutcome.NotPermitted => Refused(),
        _ => ExecutionResult.Classified(FailureClass.PermanentFailure, externalEffect: ExternalEffectStatus.Create("no-effect")),
    };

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
