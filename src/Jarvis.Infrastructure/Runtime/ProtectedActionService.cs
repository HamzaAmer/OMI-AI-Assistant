using Jarvis.Application.Events;
using Jarvis.Application.OperationWorkflows;
using Jarvis.Application.Ports;
using Jarvis.Application.TaskWorkflows;
using Jarvis.Brain;
using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Control;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.SystemControl;
using Jarvis.Infrastructure.Platform;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// The product bridge between the Brain and the protected Application model. A Brain tool call that changes the device reaches it
/// either after the owner approved that exact call (closing an application) or as a low-risk class under the standing local policy
/// (opening an ordinary catalog application); this service turns it into the ordinary Application flow and never touches Windows itself:
/// create a Task, record the authorization (owner approval or policy grant, never one disguised as the other), ready and start the Task, register the Operation, bind its immutable capability
/// invocation, start its first attempt, then ExecuteProtectedCapabilityAsync (Policy, durable Audit Intent, Capability Runtime,
/// completion). Every transition, completion and Unknown Outcome rule is the Application's and Core's own; none is reproduced here.
/// An approval is necessary but not sufficient: Policy and the Runtime decide again.
/// </summary>
public sealed class ProtectedActionService(
    TaskLifecycleService tasks,
    OperationWorkflowService operations,
    ProtectedCapabilityExecutionService execution,
    TaskClosureService closure,
    OwnerApprovalLedger ledger,
    SqliteInvocationStore invocations,
    IIdentityGenerator identities,
    IApplicationCatalog catalog,
    DesktopControl? desktopControl = null,
    ISystemBackend? systemBackend = null,
    ComputerControl? computerControl = null,
    ControlSuite? controlSuite = null) : IReversibleActionExecutor
{
    private readonly ISystemBackend _system = systemBackend ?? WindowsSystemBackend.Default;
    private readonly DesktopControl _desktop = desktopControl ?? DesktopControl.Default;
    private readonly ComputerControl _computer = computerControl ?? ComputerControl.Default;
    private readonly ActionClassifier _classifier = new(catalog, desktopControl ?? DesktopControl.Default, computerControl, controlSuite);

    private static readonly ActorIdentity Actor = ActorIdentity.ForAgent(AgentId.Create("jarvis"));
    private static readonly PrincipalId Owner = PrincipalId.Create("owner-local");

    public async Task<ToolResult> ExecuteAsync(string toolName, ToolArguments approvedArguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approvedArguments);

        if (LocalCapabilityInvocation.FromTool(toolName, approvedArguments, catalog, _desktop, _computer, controlSuite) is not { } invocation)
        {
            if (controlSuite is not null && ControlTools.IsControlTool(toolName) && ControlTools.Refusal(toolName, approvedArguments, controlSuite) is { } why)
            {
                return ToolResult.Error("Not executed: " + why);
            }

            return DesktopTools.TargetRefusal(toolName, approvedArguments, catalog, _desktop)
                   ?? ToolResult.Error("Not executed: this is not a supported protected action.");
        }

        // The class is decided here from the live catalog and desktop, never by the model: standing low-risk policy, the owner's
        // approval, or never. An action that needs the owner only enters with an approval that really passed the gate for exactly
        // these arguments.
        var verdict = _classifier.Classify(invocation);
        if (verdict.Class == ActionClass.Deny)
        {
            return ToolResult.Error("Not executed: " + verdict.Reason).With(ExecutionDisposition.PolicyDenied);
        }

        var lowRisk = verdict.Class == ActionClass.LowRisk;
        if (!lowRisk
            && (approvedArguments.ApprovalFingerprint is null
                || !string.Equals(approvedArguments.ApprovalFingerprint, ApprovalFingerprint.Of(toolName, approvedArguments), StringComparison.Ordinal)))
        {
            return ToolResult.Error("Not executed: this action was not approved by the owner.").With(ExecutionDisposition.PolicyDenied);
        }

        // An approved computer action must still be exactly what the approval prompt showed: the same items in the same state.
        // Anything that changed since (or an approval that this process never showed) is refused and the owner is asked again.
        if (invocation.Kind == LocalCapabilityKind.ComputerControl && !lowRisk
            && !_computer.MatchesApproved(approvedArguments.ApprovalFingerprint, invocation.Name))
        {
            return ToolResult.Error("Not executed: the files changed after the approval was shown (or the approval is no longer valid). Nothing was changed; ask the owner again.")
                .With(ExecutionDisposition.PolicyDenied);
        }

        // Commands may run at the same time, but two mutations of the same application take turns. Reads and other applications are not held up.
        // Computer actions take turns per path: overlapping paths wait for each other, independent ones run side by side.
        // The owner's approval (if any) was already given before this point, so waiting for the owner never holds this lock.
        // Control Expansion resources (a tab, the browser session, package management, a display configuration, the media session, the
        // default audio device, the Wi-Fi adapter, one download, the foreground) each have their own lock, so none serializes the others.
        using var turn = invocation.Kind == LocalCapabilityKind.ComputerControl && ComputerAction.TryParse(invocation.Name) is { } computerAction
            ? await _computer.Locks.AcquireAsync(computerAction.ResourceKeys, cancellationToken)
            : invocation.Kind == LocalCapabilityKind.ControlExpansion && ControlAction.TryParse(invocation.Name) is { } expandedAction && controlSuite is not null
                ? await controlSuite.Locks.AcquireAsync(expandedAction.ResourceKey, cancellationToken)
                : await _desktop.Locks.AcquireAsync(ResourceKeyOf(invocation), cancellationToken);

        // For an application start: which processes already had windows, so a new one can be recognized as the one just started.
        HashSet<int>? windowOwnersBefore = invocation.Kind == LocalCapabilityKind.OpenInstalledApplication ? [.. _desktop.Windows().Select(w => w.Pid)] : null;

        var correlation = identities.NewCorrelationId();

        if (await tasks.CreateAsync(new CreateTaskRequest(Actor, Owner) { Correlation = correlation }, cancellationToken) is not TaskLifecycleResult.Created created)
        {
            return Stopped("creating the task");
        }

        var taskId = created.Task.Id;
        // Durable linkage BEFORE anything can be invoked: the caller (the scheduler) records which Task this execution is.
        ExecutionTrace.Current?.TaskCreated(taskId.Value);
        if (lowRisk)
        {
            ledger.IssuePolicyGrant(taskId, invocation);
        }
        else
        {
            ledger.Issue(taskId, invocation);
        }

        if (await tasks.MarkReadyAsync(new MarkTaskReadyRequest(taskId, Actor, Owner) { Correlation = correlation }, cancellationToken) is not TaskLifecycleResult.MarkedReady)
        {
            return Stopped("making the task ready");
        }

        if (await tasks.StartExecutionAsync(new StartTaskExecutionRequest(taskId, Actor, Owner) { Correlation = correlation }, cancellationToken) is not TaskLifecycleResult.Started)
        {
            return Stopped("starting the task");
        }

        if (await operations.RegisterAsync(new RegisterOperationRequest(taskId, Actor, Owner) { Correlation = correlation }, cancellationToken) is not OperationWorkflowResult.Registered registered)
        {
            return Stopped("registering the operation");
        }

        var operationId = registered.Operation.Id;
        if (!invocations.Bind(operationId, invocation))
        {
            return Stopped("binding the capability");
        }

        if (await operations.StartFirstAttemptAsync(new StartFirstOperationAttemptRequest(operationId, Actor, Owner) { Correlation = correlation }, cancellationToken) is not OperationWorkflowResult.Started)
        {
            return Stopped("starting the first attempt");
        }

        var result = await execution.ExecuteProtectedCapabilityAsync(new ExecuteProtectedCapabilityRequest(operationId, Actor, Owner) { Correlation = correlation }, cancellationToken);

        // A one-action Task is closed by the Application once its Operation is completed with a known terminal outcome. An Unknown
        // Outcome (the Task waits), a pending persistence, a denial, or a retryable failure never close it.
        TaskLifecycleResult? closed = null;
        if (result is ProtectedExecutionResult.Executed { Completion: OperationWorkflowResult.Completed })
        {
            closed = await closure.CloseAsync(new CloseTaskForOperationRequest(operationId, Actor, Owner) { Correlation = correlation }, cancellationToken);
        }

        // A started application needs a moment before its window exists; the command's next step is told when it is really there.
        bool? ready = null;
        if (invocation.Kind == LocalCapabilityKind.OpenInstalledApplication && result is ProtectedExecutionResult.Executed { Execution.IsSuccess: true })
        {
            _desktop.ConfirmApplication(invocation.Readable);
            ready = await _desktop.WaitForWindowAsync(invocation.Readable, invocation.Name, windowOwnersBefore, cancellationToken);
        }

        return Describe(result, invocation, closed, ready, operationId.Value).With(DispositionOf(result), taskId.Value);
    }

    /// <summary>The application a protected action works on, as a lock key: all mutations of one application serialize, different ones do not.</summary>
    private string ResourceKeyOf(LocalCapabilityInvocation invocation)
    {
        var application = invocation.Kind switch
        {
            LocalCapabilityKind.OpenInstalledApplication => invocation.Readable,
            LocalCapabilityKind.TerminateProcess => invocation.Name,
            LocalCapabilityKind.CloseAllWindows => invocation.ApplicationAndCount?.Application,
            LocalCapabilityKind.InvokeUiElement => WindowOfElement(invocation.Name)?.Application,
            LocalCapabilityKind.SetUiText or LocalCapabilityKind.ScrollUi or LocalCapabilityKind.SetUiRange => WindowOfElement(invocation.ElementPart)?.Application,
            LocalCapabilityKind.SystemControl => null,
            _ => _desktop.WindowById(invocation.Name)?.Application,
        };
        if (invocation.Kind == LocalCapabilityKind.SystemControl && SystemAction.TryParse(invocation.Name) is { } system)
        {
            // Changes to the same system resource take turns; different resources (volume and clipboard, say) run side by side.
            return system.ResourceKey;
        }

        return "app:" + ApplicationCatalog.Normalize(application ?? "other");
    }

    // An element id is "el-<window part>-<element part>" and the window it belongs to is "win-<window part>".
    private WindowInfo? WindowOfElement(string elementId) => elementId.Length >= 11 ? _desktop.WindowById("win-" + elementId[3..11]) : null;

    private static ToolResult Stopped(string step) =>
        ToolResult.Error($"Not executed: JARVIS could not finish {step}, so nothing was done on the computer.")
            .With(ExecutionDisposition.UnavailableBeforeExecution);

    /// <summary>The structured certainty of a protected execution, straight from the Application result (never from wording).</summary>
    private static ExecutionDisposition DispositionOf(ProtectedExecutionResult result) => result switch
    {
        ProtectedExecutionResult.Executed executed => OfExecution(executed.Execution),
        ProtectedExecutionResult.ExecutedCompletionPending pending => OfExecution(pending.Execution),
        ProtectedExecutionResult.PolicyDenied => ExecutionDisposition.PolicyDenied,
        _ => ExecutionDisposition.UnavailableBeforeExecution,
    };

    private static ExecutionDisposition OfExecution(Jarvis.Core.Failure.ExecutionResult execution) =>
        execution.IsSuccess ? ExecutionDisposition.Succeeded
        : execution.IsUnknownOutcome ? ExecutionDisposition.UnknownOutcome
        : ExecutionDisposition.KnownFailure;

    private ToolResult Describe(ProtectedExecutionResult result, LocalCapabilityInvocation invocation, TaskLifecycleResult? closed, bool? ready = null, string? operationId = null)
    {
        var audit = result.Audit?.ToString();
        switch (result)
        {
            case ProtectedExecutionResult.Executed executed:
                return Outcome(executed.Execution, invocation, audit, "persisted", TaskState(closed), ready, operationId);
            case ProtectedExecutionResult.ExecutedCompletionPending pending:
                return Outcome(pending.Execution, invocation, audit, "pending", "not closed: completion pending", null, operationId);
            case ProtectedExecutionResult.PolicyDenied:
                return ToolResult.Error("Not executed: denied by policy.");
            case ProtectedExecutionResult.PolicyUnavailable:
                return ToolResult.Error("Not executed: policy could not decide, so nothing was done.");
            case ProtectedExecutionResult.AuditUnavailableBeforeExecution:
                return ToolResult.Error("Not executed: the audit trail is unavailable, so nothing was done.");
            case ProtectedExecutionResult.RuntimeUnavailableBeforeExecution:
                return ToolResult.Error("Not executed: the execution runtime was unavailable; nothing was done.");
            default:
                return ToolResult.Error($"Not executed ({result.GetType().Name}).");
        }
    }

    /// <summary>The wording of the dialog a window that would not close is showing, read only; null if nothing identifiable is there.</summary>
    private string? BlockingDialogOf(LocalCapabilityInvocation invocation)
    {
        var candidates = invocation.Kind switch
        {
            LocalCapabilityKind.CloseWindow => _desktop.WindowById(invocation.Name) is { } one ? [one] : [],
            LocalCapabilityKind.CloseAllWindows when invocation.ApplicationAndCount is { } all => _desktop.WindowsOfApplication(all.Application),
            _ => (IReadOnlyList<WindowInfo>)[],
        };
        return candidates.Select(_desktop.BlockingDialog).FirstOrDefault(text => text is not null);
    }

    /// <summary>The state after a system change, read back from Windows, so the answer is what really is and not what was asked.</summary>
    private string? ReadBack(SystemAction action)
    {
        switch (action.Operation)
        {
            case SystemOperation.VolumeSet or SystemOperation.VolumeChange or SystemOperation.Mute or SystemOperation.Unmute:
                return _system.GetAudio() is { } audio ? $"volume {audio.Percent}%{(audio.Muted ? ", muted" : string.Empty)}" : null;
            case SystemOperation.BrightnessSet or SystemOperation.BrightnessChange:
                // The panel fades and Windows can report a stale value for a moment: report the first value that holds still.
                var reading = _system.GetBrightness();
                for (var attempt = 0; attempt < 6 && reading.Supported; attempt++)
                {
                    Thread.Sleep(300);
                    var next = _system.GetBrightness();
                    if (next == reading)
                    {
                        break;
                    }

                    reading = next;
                }

                return reading.Supported ? $"brightness {reading.Percent}%" : null;
            case SystemOperation.WifiOn or SystemOperation.WifiOff or SystemOperation.BluetoothOn or SystemOperation.BluetoothOff:
                var network = _system.GetNetworkAsync().GetAwaiter().GetResult();
                var wifi = action.Operation is SystemOperation.WifiOn or SystemOperation.WifiOff;
                return $"{(wifi ? "Wi-Fi" : "Bluetooth")} is {((wifi ? network.Wifi : network.Bluetooth).On ? "on" : "off")}";
            case SystemOperation.ClipboardSet:
                return $"copied {action.Text.Length} characters";
            default:
                return null;
        }
    }

    private static string TaskState(TaskLifecycleResult? closed) => closed switch
    {
        TaskLifecycleResult.Closed done => done.Task.State.Name,
        null => "left as is",
        TaskLifecycleResult.NotClosable blocked => $"left open ({blocked.Reason})",
        _ => $"not closed ({closed.GetType().Name})",
    };

    private ToolResult Outcome(
        Jarvis.Core.Failure.ExecutionResult execution, LocalCapabilityInvocation invocation, string? audit, string completion, string task, bool? ready = null,
        string? operationId = null)
    {
        if (invocation.Kind == LocalCapabilityKind.ComputerControl && ComputerAction.TryParse(invocation.Name) is { } computerAction)
        {
            var detail = operationId is null ? null : _computer.Results.Take(operationId);
            if (execution.IsSuccess)
            {
                return ToolResult.Ok(new
                {
                    status = "success",
                    action = computerAction.Describe.TrimEnd('?'),
                    detail = detail?.Message,
                    items = detail?.ItemsDone,
                    bytes = detail?.Bytes,
                    path = detail?.Path,
                    recorded = completion,
                    task,
                    audit,
                });
            }

            if (!execution.IsUnknownOutcome)
            {
                var partial = detail is { Status: ComputerStatus.Partial };
                return ToolResult.Error((detail?.Message ?? "Windows refused that, or it cannot be done. Nothing was changed.")
                    + (partial ? " (partial result)" : string.Empty));
            }
        }
        if (invocation.Kind == LocalCapabilityKind.ControlExpansion && ControlAction.TryParse(invocation.Name) is { } expanded)
        {
            var detail = operationId is null ? null : controlSuite?.Results.Take(operationId);
            if (execution.IsSuccess)
            {
                return ToolResult.Ok(new { status = "success", action = expanded.Describe.TrimEnd('?'), detail = detail?.Message, data = detail?.Data, recorded = completion, task, audit });
            }

            if (!execution.IsUnknownOutcome)
            {
                return ToolResult.Error(detail?.Message ?? "That could not be done. Nothing was changed.");
            }
        }

        if (invocation.Kind == LocalCapabilityKind.SystemControl && SystemAction.TryParse(invocation.Name) is { } system)
        {
            if (execution.IsSuccess)
            {
                return ReadBack(system) is { } state
                    ? ToolResult.Ok(new { status = "success", action = system.Describe, state, recorded = completion, task, audit })
                    : ToolResult.Ok(new { status = "success", action = system.Describe, recorded = completion, task, audit });
            }

            if (!execution.IsUnknownOutcome)
            {
                return ToolResult.Error("Windows refused that, or this device cannot do it. Nothing was changed.");
            }
        }

        if (execution.IsSuccess)
        {
            return ready is { } windowReady
                ? ToolResult.Ok(new { status = "success", action = invocation.Kind.ToString(), application = invocation.Readable, recorded = completion, task, audit, windowReady })
                : ToolResult.Ok(new { status = "success", action = invocation.Kind.ToString(), application = invocation.Readable, recorded = completion, task, audit });
        }

        if (execution.ExternalEffect?.Value == "close-requested-still-open")
        {
            var application = invocation.Readable;
            var waiting = BlockingDialogOf(invocation);
            return ToolResult.Error(waiting is null
                ? $"{application} did not close: it is still open and may have a blocking dialog. Nothing was forced and no answer was chosen; ask the owner what to do."
                : $"{application} did not close: it is waiting on \"{waiting}\". Nothing was forced and no answer was chosen; ask the owner what to do.");
        }

        if (execution.IsUnknownOutcome)
        {
            return ToolResult.Error(
                "The outcome of this action is UNKNOWN: it may or may not have happened. It was recorded for reconciliation and will not be retried automatically. Do not claim it succeeded or failed.");
        }

        return ToolResult.Error($"The action did not succeed ({execution.Classification!.Name}). No change was made to the computer.");
    }
}
