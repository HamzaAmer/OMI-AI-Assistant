using Jarvis.Application.Ports;
using Jarvis.Core.Identity;

namespace Jarvis.Infrastructure.Platform;

/// <summary>
/// Generates strongly typed identities from time-ordered GUIDs (UUID version 7), prefixed with the kind of identity for readability.
/// Every call returns a new, unique value; nothing is hard-coded.
/// </summary>
public sealed class GuidIdentityGenerator : IIdentityGenerator
{
    private static string Next(string kind) => $"{kind}-{Guid.CreateVersion7():N}";

    public TaskId NewTaskId() => TaskId.Create(Next("task"));

    public ExecutionAttemptId NewExecutionAttemptId() => ExecutionAttemptId.Create(Next("exec"));

    public OperationId NewOperationId() => OperationId.Create(Next("op"));

    public OperationAttemptId NewOperationAttemptId() => OperationAttemptId.Create(Next("opattempt"));

    public MessageId NewMessageId() => MessageId.Create(Next("msg"));

    public EventId NewEventId() => EventId.Create(Next("evt"));

    public CorrelationId NewCorrelationId() => CorrelationId.Create(Next("corr"));

    public CausationId NewCausationId() => CausationId.Create(Next("caus"));
}
