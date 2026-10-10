using Jarvis.Core.Identity;

namespace Jarvis.Application.Ports;

/// <summary>
/// Identity Generation Port. Core validates identities but never generates them; the application layer obtains new ones
/// here and passes them into Core as explicit context. Every identity returned must be stable, unique within its required
/// scope and immutable once assigned. No generation scheme (and no identifier format) is chosen by this port.
/// </summary>
public interface IIdentityGenerator
{
    TaskId NewTaskId();

    ExecutionAttemptId NewExecutionAttemptId();

    OperationId NewOperationId();

    OperationAttemptId NewOperationAttemptId();

    MessageId NewMessageId();

    EventId NewEventId();

    CorrelationId NewCorrelationId();

    CausationId NewCausationId();
}