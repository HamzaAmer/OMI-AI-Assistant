using Jarvis.Brain;
using Jarvis.Scheduling;
using Jarvis.Shell;

namespace Jarvis.Runtime;

/// <summary>What a reminder channel is asked to deliver. The text is data: it is shown, never interpreted.</summary>
public sealed record ReminderNotice(string OccurrenceId, int Ref, string Title, bool Late, DateTimeOffset ScheduledForUtc);

/// <summary>One way a reminder can reach the owner. The result is recorded per channel, so a retry never repeats a delivered one.</summary>
public interface IReminderChannel
{
    string Name { get; }

    Task<bool> SendAsync(ReminderNotice notice, CancellationToken cancellationToken);
}

/// <summary>
/// The local delivery sink: the runtime's own activity/state. The IPC service attaches itself as the sink, so a reminder is recorded
/// (and replayed to a Desktop that connects later) whether or not any client is open.
/// </summary>
public sealed class RuntimeActivityChannel : IReminderChannel
{
    public string Name => "desktop";

    public Action<ReminderNotice>? Sink { get; set; }

    public Task<bool> SendAsync(ReminderNotice notice, CancellationToken cancellationToken)
    {
        if (Sink is not { } sink)
        {
            return Task.FromResult(false);
        }

        sink(notice);
        return Task.FromResult(true);
    }
}

/// <summary>Sends the reminder to the owner's private Telegram chat (only the one authenticated owner id is ever addressed).</summary>
public sealed class TelegramReminderChannel(Jarvis.Infrastructure.Telegram.ITelegramApi api, long ownerUserId) : IReminderChannel
{
    public string Name => "telegram";

    public async Task<bool> SendAsync(ReminderNotice notice, CancellationToken cancellationToken)
    {
        var text = (notice.Late ? "⏰ (متأخر / late) " : "⏰ ") + notice.Title;
        await api.SendTextAsync(ownerUserId, text, null, cancellationToken);
        return true;
    }
}

/// <summary>
/// What a due occurrence does in this runtime. A reminder is only delivered. A command goes through the SAME scheduler, Brain, tools,
/// policy and approvals as a typed command (origin "scheduled"): nothing here calls a capability directly, and no approval from the
/// time the schedule was created is reused. A result that may or may not have happened is recorded as unknown and never retried.
/// </summary>
public sealed class ScheduledOccurrenceHandler : IOccurrenceHandler
{
    private static readonly AsyncLocal<IOccurrenceProgress?> Current = new();

    private readonly IReadOnlyList<IReminderChannel> _channels;
    private readonly Func<string, IExecutionTrace, CancellationToken, Task<BrainReply>> _runCommand;
    private readonly IExecutionFacts? _facts;
    private readonly Action<string> _log;

    public ScheduledOccurrenceHandler(
        IReadOnlyList<IReminderChannel> channels,
        Func<string, IExecutionTrace, CancellationToken, Task<BrainReply>> runCommand,
        IApprovalAuthority? authority,
        Action<string>? log = null,
        IExecutionFacts? facts = null)
    {
        _channels = channels;
        _runCommand = runCommand;
        _facts = facts;
        _log = log ?? (_ => { });
        if (authority is not null)
        {
            // Raised synchronously inside the command that asked: the ambient progress tells which occurrence is waiting.
            authority.Raised += _ => Current.Value?.AwaitingApproval();
        }
    }

    public async Task<OccurrenceOutcome> HandleAsync(ScheduledTask task, ScheduledOccurrence occurrence, IOccurrenceProgress progress, CancellationToken cancellationToken)
    {
        return task.Action == ScheduleAction.Reminder
            ? await DeliverAsync(task, occurrence, progress, cancellationToken)
            : await RunAsync(task, progress, cancellationToken);
    }

    private async Task<OccurrenceOutcome> DeliverAsync(ScheduledTask task, ScheduledOccurrence occurrence, IOccurrenceProgress progress, CancellationToken cancellationToken)
    {
        var notice = new ReminderNotice(occurrence.Id, task.Ref, task.Title, occurrence.Late, occurrence.ScheduledForUtc);
        var delivered = occurrence.Delivery.Values.Any(v => v == "ok");
        foreach (var channel in _channels)
        {
            if (occurrence.Delivery.TryGetValue(channel.Name, out var state) && state == "ok")
            {
                continue;
            }

            try
            {
                var ok = await channel.SendAsync(notice, cancellationToken);
                progress.Delivery(channel.Name, ok ? "ok" : "failed");
                delivered |= ok;
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                progress.Delivery(channel.Name, "failed");
                _log($"reminder: channel {channel.Name} failed ({failure.GetType().Name})");
            }
        }

        // At least one configured channel confirmed: delivered. None did: bounded retry, only for the channels that have not confirmed.
        return delivered ? OccurrenceOutcome.Delivered() : OccurrenceOutcome.Retry("no reminder channel was available");
    }

    private async Task<OccurrenceOutcome> RunAsync(ScheduledTask task, IOccurrenceProgress progress, CancellationToken cancellationToken)
    {
        if (new LocalIntentRouter().TryRoute(task.Request) is null)
        {
            return OccurrenceOutcome.Failed("the scheduled command is no longer understood locally");
        }

        Current.Value = progress;
        BrainReply reply;
        try
        {
            reply = await _runCommand(task.Request, new LinkingTrace(progress), cancellationToken);
        }
        finally
        {
            Current.Value = null;
        }

        return Classify(reply);
    }

    /// <summary>
    /// The occurrence outcome of a finished command, from its STRUCTURED execution result only. The reply text is presentation: it is
    /// never searched, so wording (any language) cannot change what the scheduler believes happened.
    /// </summary>
    public static OccurrenceOutcome Classify(BrainReply reply)
    {
        var text = reply.Text ?? string.Empty;
        return reply.Execution.Disposition switch
        {
            ExecutionDisposition.Succeeded => OccurrenceOutcome.Succeeded(Clip(text)),
            ExecutionDisposition.UnknownOutcome => OccurrenceOutcome.Unknown("the execution reported an unknown outcome"),
            ExecutionDisposition.PolicyDenied => OccurrenceOutcome.Failed("denied by policy or the owner"),
            ExecutionDisposition.Cancelled => OccurrenceOutcome.Failed("cancelled"),
            ExecutionDisposition.AwaitingApproval => OccurrenceOutcome.Waiting("waiting for the owner"),
            // Known not to have been invoked: a bounded, backed-off retry is safe by the execution layer's own rules.
            ExecutionDisposition.UnavailableBeforeExecution => OccurrenceOutcome.Retry("unavailable before execution"),
            ExecutionDisposition.KnownFailure => OccurrenceOutcome.Failed(Clip(text)),
            // Nothing protected was executed (a plain answer): the command's own status decides.
            _ => reply.Halted ? OccurrenceOutcome.Failed("stopped")
                : reply.Failed || reply.LocalToolSucceeded == false ? OccurrenceOutcome.Failed(Clip(text))
                : OccurrenceOutcome.Succeeded(Clip(text)),
        };
    }

    public Task<Reconciliation> ReconcileAsync(ScheduledTask task, ScheduledOccurrence occurrence, CancellationToken cancellationToken)
    {
        var reference = occurrence.ExecutionRef;
        if (string.IsNullOrEmpty(reference))
        {
            // No tool that may change anything had begun, and no Task existed: it is certain that nothing happened.
            return Task.FromResult(Reconciliation.NotInvoked);
        }

        if (reference.StartsWith(ToolPrefix, StringComparison.Ordinal) || _facts is null)
        {
            // A tool that may change things was invoked and left no Task or journal: nothing can establish the result.
            return Task.FromResult(Reconciliation.Unknown);
        }

        return Task.FromResult(_facts.Lookup(reference) switch
        {
            ExecutionFact.NotInvoked => Reconciliation.NotInvoked,
            ExecutionFact.Succeeded => Reconciliation.Decided(OccurrenceOutcome.Succeeded("confirmed by the execution record")),
            ExecutionFact.KnownFailure => Reconciliation.Decided(OccurrenceOutcome.Failed("the execution record shows a known failure")),
            _ => Reconciliation.Unknown,
        });
    }

    private const string ToolPrefix = "tool:";

    // Persists, before the effect, which Task (or non-Task tool) this occurrence is running: the durable linkage recovery reads.
    private sealed class LinkingTrace(IOccurrenceProgress progress) : IExecutionTrace
    {
        private string? _linked;

        public void ToolInvoking(string tool)
        {
            if (_linked is null)
            {
                _linked = ToolPrefix + tool;
                progress.Started(_linked);
            }
        }

        public void TaskCreated(string taskId)
        {
            _linked = taskId;
            progress.Started(taskId);
        }
    }

    private static string Clip(string text) => text.Length <= 120 ? text : text[..120];
}