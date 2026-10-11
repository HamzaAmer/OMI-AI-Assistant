using Jarvis.Application.Events;
using Jarvis.Application.OperationWorkflows;
using Jarvis.Application.Ports;
using Jarvis.Application.TaskWorkflows;
using Jarvis.Brain;
using Jarvis.Core.Contracts;
using Jarvis.Core.Identity;
using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Capabilities;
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
    IApplicationCatalog catalog) : IReversibleActionExecutor
{
    private static readonly ActorIdentity Actor = ActorIdentity.ForAgent(AgentId.Create("jarvis"));
    private static readonly PrincipalId Owner = PrincipalId.Create("owner-local");

    public async Task<ToolResult> ExecuteAsync(string toolName, ToolArguments approvedArguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approvedArguments);

        // The class of the action is fixed by the tool, never by the model: opening an installed application is the one low-risk class.
        var lowRisk = toolName == WindowsTools.OpenApplication;

        // Everything else only enters with an approval that really passed the approval gate, for exactly these arguments.
        if (!lowRisk
            && (approvedArguments.ApprovalFingerprint is null
                || !string.Equals(approvedArguments.ApprovalFingerprint, ApprovalFingerprint.Of(toolName, approvedArguments), StringComparison.Ordinal)))
        {
            return ToolResult.Error("Not executed: this action was not approved by the owner.");
        }

        if (LocalCapabilityInvocation.FromTool(toolName, approvedArguments, catalog) is not { } invocation)
        {
            return lowRisk
                ? WindowsTools.OpenRefusal(catalog.Resolve(approvedArguments.GetString("name")), approvedArguments.GetString("name"))
                  ?? ToolResult.Error("Not executed: this application cannot be opened.")
                : ToolResult.Error("Not executed: this is not a supported protected action.");
        }

        var correlation = identities.NewCorrelationId();

        if (await tasks.CreateAsync(new CreateTaskRequest(Actor, Owner) { Correlation = correlation }, cancellationToken) is not TaskLifecycleResult.Created created)
        {
            return Stopped("creating the task");
        }

        var taskId = created.Task.Id;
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

        return Describe(result, invocation, closed);
    }

    private static ToolResult Stopped(string step) =>
        ToolResult.Error($"Not executed: JARVIS could not finish {step}, so nothing was done on the computer.");

    private static ToolResult Describe(ProtectedExecutionResult result, LocalCapabilityInvocation invocation, TaskLifecycleResult? closed)
    {
        var audit = result.Audit?.ToString();
        switch (result)
        {
            case ProtectedExecutionResult.Executed executed:
                return Outcome(executed.Execution, invocation, audit, "persisted", TaskState(closed));
            case ProtectedExecutionResult.ExecutedCompletionPending pending:
                return Outcome(pending.Execution, invocation, audit, "pending", "not closed: completion pending");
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

    private static string TaskState(TaskLifecycleResult? closed) => closed switch
    {
        TaskLifecycleResult.Closed done => done.Task.State.Name,
        null => "left as is",
        TaskLifecycleResult.NotClosable blocked => $"left open ({blocked.Reason})",
        _ => $"not closed ({closed.GetType().Name})",
    };

    private static ToolResult Outcome(Jarvis.Core.Failure.ExecutionResult execution, LocalCapabilityInvocation invocation, string? audit, string completion, string task)
    {
        if (execution.IsSuccess)
        {
            return ToolResult.Ok(new { status = "success", action = invocation.Kind.ToString(), application = invocation.Readable, recorded = completion, task, audit });
        }

        if (execution.IsUnknownOutcome)
        {
            return ToolResult.Error(
                "The outcome of this action is UNKNOWN: it may or may not have happened. It was recorded for reconciliation and will not be retried automatically. Do not claim it succeeded or failed.");
        }

        return ToolResult.Error($"The action did not succeed ({execution.Classification!.Name}). No change was made to the computer.");
    }
}
