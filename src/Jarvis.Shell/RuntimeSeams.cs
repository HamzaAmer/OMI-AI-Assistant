using Jarvis.Brain;
using Jarvis.Infrastructure.Computer;
using Jarvis.Ipc;
using Jarvis.Memory;

namespace Jarvis.Shell;

/// <summary>The runtime is not reachable right now (it is offline or restarting). A command that hits it fails with this, not "AI unavailable".</summary>
public sealed class RuntimeUnavailableException(string message) : Exception(message);

/// <summary>
/// What the shell needs from "the thing that runs commands": send a request, observe its lifecycle, run an owner-initiated tool.
/// In-process it is the Brain; in the Desktop it is the always-on runtime behind a local pipe. The shell cannot tell the difference.
/// </summary>
public interface IRuntimeBrain
{
    IBrainObserver? Observer { get; set; }

    Task<BrainReply> RespondAsync(string text, CancellationToken cancellationToken);

    Task<BrainReply> InvokeToolAsync(string label, string tool, string argumentsJson, CancellationToken cancellationToken);
}

public sealed class LocalRuntimeBrain(BrainService brain) : IRuntimeBrain
{
    public IBrainObserver? Observer
    {
        get => brain.Observer;
        set => brain.Observer = value;
    }

    public Task<BrainReply> RespondAsync(string text, CancellationToken cancellationToken) => brain.RespondAsync(text, cancellationToken);

    public Task<BrainReply> InvokeToolAsync(string label, string tool, string argumentsJson, CancellationToken cancellationToken) =>
        brain.InvokeToolAsync(label, tool, argumentsJson, cancellationToken);
}

/// <summary>Accepts a unit of work and returns how to cancel it. In-process the command scheduler runs it; remotely the runtime's does.</summary>
public interface ICommandSubmitter
{
    Action Submit(Func<CancellationToken, Task> work);
}

public sealed class SchedulerSubmitter(CommandScheduler scheduler) : ICommandSubmitter
{
    public Action Submit(Func<CancellationToken, Task> work) => scheduler.Submit(work).Cancel;
}

/// <summary>Runs the request call at once on a worker: the real queueing and limits live in the runtime that receives it.</summary>
public sealed class DirectSubmitter : ICommandSubmitter
{
    public Action Submit(Func<CancellationToken, Task> work)
    {
        var cancel = new CancellationTokenSource();
        _ = Task.Run(() => work(cancel.Token));
        return cancel.Cancel;
    }
}

/// <summary>The voice controls a client can send to the runtime (enable, mute, push-to-talk...). The runtime owns the voice itself.</summary>
public interface IVoiceControl
{
    void Send(string action, string? value = null);
}

public sealed record ProgressInfo(string Id, string Verb, string? CommandId, int Percent, string Text);

public interface IProgressSource
{
    IReadOnlyList<ProgressInfo> Active();
}

public sealed class BoardProgressSource(ProgressBoard board) : IProgressSource
{
    public IReadOnlyList<ProgressInfo> Active() =>
        [.. board.Active().Select(p => new ProgressInfo(p.Id, p.Verb, p.CommandId, p.Percent, p.Text))];
}

public sealed record MemoryRow(MemoryCategory Category, string Key, string Value);

/// <summary>The "About you" panel's view of personal memory. Prepare never stores anything; the write is a separate approved command.</summary>
public interface IMemoryPanel
{
    event Action? Changed;

    IReadOnlyList<MemoryRow> Items();

    MemoryImportPreview Prepare(string fileName, string json);

    void Discard(string token);

    void Forget(MemoryCategory category, string key);
}

/// <summary>The panel over the in-process memory service (also what the runtime uses to answer a client).</summary>
public sealed class LocalMemoryPanel : IMemoryPanel
{
    private readonly PersonalMemory _memory;

    public LocalMemoryPanel(PersonalMemory memory)
    {
        _memory = memory;
        memory.Changed += () => Changed?.Invoke();
    }

    public event Action? Changed;

    public IReadOnlyList<MemoryRow> Items() => [.. _memory.List().Select(r => new MemoryRow(r.Category, r.Key, r.Value))];

    public MemoryImportPreview Prepare(string fileName, string json)
    {
        var parsed = MemoryImportParser.Parse(json);
        if (!parsed.Ok)
        {
            return MemoryImportPreview.Failed(fileName, parsed.Error!);
        }

        var plan = _memory.PlanImport(parsed.Candidates!, parsed.Warnings);
        return MemoryImportPreview.From(fileName, plan, plan.HasChanges ? _memory.Stage(plan) : null);
    }

    public void Discard(string token) => _memory.Discard(token);

    public void Forget(MemoryCategory category, string key) =>
        _memory.Forget(_memory.PlanForget(category, key, null), CommandOrigin.Desktop);
}

/// <summary>One schedule as the shell shows it (the runtime owns the real one).</summary>
public sealed record ScheduleRow(int Ref, string Title, string Action, string Kind, string Status, string WhenText, DateTimeOffset? Next, string? LastStatus);

/// <summary>One agent task (a multi-step run) as the shell shows it. The runtime owns the real one.</summary>
public sealed record RunRow(int Ref, string Goal, string Status, string Origin, int StepsDone, int StepsTotal, string? CurrentStep, string? Question, string? LastEvent, string? Result);

/// <summary>The "Agent tasks" panel's source. The runtime owns every run; the shell lists them and asks to pause, resume, cancel or answer.</summary>
public interface IRunSource
{
    event Action? Changed;

    IReadOnlyList<RunRow> Items();

    Task<bool> ActAsync(int reference, string action, string? text = null, CancellationToken cancellationToken = default);
}

/// <summary>A reminder that reached the owner.</summary>
public sealed record ReminderNote(string OccurrenceId, int Ref, string Title, bool Late, DateTimeOffset ScheduledUtc);

/// <summary>The "Tasks" panel's source. The runtime owns scheduling; the shell only lists, and asks for pause, resume, cancel or run-now.</summary>
public interface IScheduleSource
{
    event Action? Changed;

    event Action<ReminderNote>? ReminderDue;

    IReadOnlyList<ScheduleRow> Items();

    Task<bool> ActAsync(int reference, string action, CancellationToken cancellationToken = default);
}

/// <summary>The "Focus" panel's source. The runtime owns the personal agent; the shell reads it and asks for focus and resolve.</summary>
public interface IAgentSource
{
    event Action? Changed;

    event Action<string>? NoticeRaised;

    AgentSnapshotDto? Current();

    Task<bool> SetFocusAsync(string name, CancellationToken cancellationToken = default);

    Task<bool> ResolveLoopAsync(int reference, CancellationToken cancellationToken = default);
}

/// <summary>Answers "can this command's result go over the chat?": a command that came from the desktop is answered on the desktop.</summary>
public sealed class OriginAwareDelivery(IOwnerDelivery inner) : IOwnerDelivery
{
    // A command from the desktop or from the owner's voice is answered where the owner is (the desktop), not sent over Telegram.
    public bool CanDeliver => inner.CanDeliver && CommandOrigin.Current != CommandOrigin.Desktop && CommandOrigin.Current != CommandOrigin.Voice;

    public long MaxFileBytes => inner.MaxFileBytes;

    public Task<bool> SendFileAsync(string path, string caption, CancellationToken cancellationToken) => inner.SendFileAsync(path, caption, cancellationToken);

    public Task<bool> SendPhotoAsync(string path, string caption, CancellationToken cancellationToken) => inner.SendPhotoAsync(path, caption, cancellationToken);
}

/// <summary>Used when no AI provider is configured: every request fails with a plain message, so the runtime stays alive and honest.</summary>
public sealed class UnavailableLlm : ILlmClient
{
    public Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default) =>
        throw new LlmException("No AI provider is configured.") { Category = LlmFailureCategory.ConfigurationMissing };
}
