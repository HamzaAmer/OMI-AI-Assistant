using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jarvis.Ipc;

/// <summary>The wire contract between the JARVIS runtime and a client (the Desktop). Local, per-user, versioned, bounded.</summary>
public static class IpcProtocol
{
    /// <summary>Bumped on any incompatible change. A client and runtime with different versions refuse each other; nothing is guessed.</summary>
    public const int Version = 1;

    /// <summary>The largest single message. Bigger payloads (files, screenshots) never cross the pipe: only their location does.</summary>
    public const int MaxFrameBytes = 4 * 1024 * 1024;

    public const string VersionMismatchMessage = "Desktop and Runtime versions do not match.";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>One pipe per data directory (one owner profile). Not guessable across profiles, and the pipe itself is current-user only.</summary>
    public static string PipeName(string dataDirectory)
    {
        var normalized = Path.GetFullPath(dataDirectory).TrimEnd('\\').ToUpperInvariant();
        return "JARVIS.Runtime." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..24];
    }
}

/// <summary>Message type names. Requests and replies share an id; events (<c>ev.*</c>) are pushed by the runtime.</summary>
public static class Msg
{
    public const string Hello = "hello";
    public const string Reply = "reply";
    public const string Ping = "ping";
    public const string Chat = "chat";
    public const string Invoke = "invoke";
    public const string Cancel = "cancel";
    public const string Approve = "approve";
    public const string Status = "status";
    public const string Apps = "apps";
    public const string Quick = "quick";
    public const string MemoryItems = "memory.items";
    public const string MemoryPrepare = "memory.prepare";
    public const string MemoryDiscard = "memory.discard";
    public const string MemoryForget = "memory.forget";
    public const string Shutdown = "shutdown";
    public const string VoiceCommand = "voice.command";
    public const string Schedules = "schedules.list";
    public const string ScheduleAct = "schedules.act";
    public const string Agent = "agent.snapshot";
    public const string AgentFocus = "agent.focus.set";
    public const string AgentLoopResolve = "agent.loop.resolve";
    public const string AgentBrief = "agent.brief";
    public const string Runs = "runs.list";
    public const string RunAct = "runs.act";

    public const string EvCommandStarted = "ev.command.started";
    public const string EvThinking = "ev.thinking";
    public const string EvToolStarted = "ev.tool.started";
    public const string EvToolFinished = "ev.tool.finished";
    public const string EvCommandFinished = "ev.command.finished";
    public const string EvApprovalRaised = "ev.approval.raised";
    public const string EvApprovalResolved = "ev.approval.resolved";
    public const string EvMemoryChanged = "ev.memory.changed";
    public const string EvTelegram = "ev.telegram";
    public const string EvProvider = "ev.provider";
    public const string EvProgress = "ev.progress";
    public const string EvHealth = "ev.health";
    public const string EvReplayBegin = "ev.replay.begin";
    public const string EvReplayEnd = "ev.replay.end";
    public const string EvShutdown = "ev.shutdown";
    public const string EvSchedules = "ev.schedules";
    public const string EvScheduleEvent = "ev.schedule.event";
    public const string EvReminder = "ev.reminder";
    public const string EvAgent = "ev.agent";
    public const string EvRuns = "ev.runs";
    public const string EvAgentNotice = "ev.agent.notice";
    public const string EvVoice = "ev.voice";
}

/// <summary>One framed message: protocol version, type, an optional request id and a JSON body.</summary>
public sealed record IpcEnvelope(int V, string Type, string? Id, JsonElement? Body)
{
    public static IpcEnvelope Create(string type, object? body = null, string? id = null) =>
        new(IpcProtocol.Version, type, id, body is null ? null : JsonSerializer.SerializeToElement(body, IpcProtocol.Json));

    public T? Read<T>() => Body is { } body ? body.Deserialize<T>(IpcProtocol.Json) : default;
}

// ---- requests (client → runtime)
public sealed record HelloBody(int Protocol, string Client);

public sealed record ChatBody(string Text, string Correlation);

public sealed record InvokeBody(string Label, string Tool, string ArgumentsJson, string Correlation);

public sealed record CancelBody(string Correlation);

public sealed record ApproveBody(string Id, bool Approve);

public sealed record StatusBody(bool Full);

public sealed record QuickBody(string Tool, string ArgumentsJson);

public sealed record MemoryPrepareBody(string FileName, string Json);

public sealed record TokenBody(string Token);

public sealed record ForgetBody(string Category, string Key);

// ---- replies and shared bodies
public sealed record AckReply(bool Ok, string? Message = null);

public sealed record HelloReply(bool Ok, int Protocol, string? Message, HealthDto? Health);

/// <summary>The outcome of one command. No domain objects cross the pipe: only what a client needs to show.</summary>
public sealed record ReplyDto(string Text, bool Halted, bool Failed, string? Model, int Handled, string Route, bool? LocalToolSucceeded);

/// <summary>A lightweight runtime health reading. It never carries keys, tokens or memory.</summary>
public sealed record HealthDto(
    bool Online,
    long UptimeSeconds,
    string Telegram,
    bool MemoryReady,
    bool SchedulerReady,
    string Provider,
    int PendingApprovals,
    int RunningCommands,
    int Clients,
    int Protocol);

// ---- events (runtime → client)
public sealed record CommandStartedEvent(string CommandId, string Text, string? Origin, string? Correlation);

public sealed record CommandIdEvent(string CommandId);

public sealed record ToolStartedEvent(string CommandId, string Tool, string Description, string Safety);

public sealed record ToolFinishedEvent(string CommandId, string Tool, string Description, bool Success, string Content);

public sealed record CommandFinishedEvent(string CommandId, ReplyDto Reply);

public sealed record ApprovalRaisedEvent(string Id, string Summary, string CommandId, DateTimeOffset ExpiresAt);

public sealed record ApprovalResolvedEvent(string Id, string State);

public sealed record TelegramEvent(string Status);

public sealed record ProviderEvent(string Line);

public sealed record ProgressItemDto(string Id, string Verb, string? CommandId, int Percent, string Text);

public sealed record ProgressEvent(IReadOnlyList<ProgressItemDto> Items);

public sealed record MemoryRowDto(string Category, string Key, string Value);

public sealed record MemoryChangedEvent(IReadOnlyList<MemoryRowDto> Items);

// ---- scheduling (the runtime owns every schedule; a client only lists and acts on them)
public sealed record ScheduleActionBody(int Ref, string Action);

public sealed record ScheduleDto(
    int Ref, string Title, string Action, string Kind, string Status, string WhenText, string? NextUtc, string? LastStatus, string? LastUtc);

public sealed record ScheduleListDto(IReadOnlyList<ScheduleDto> Items);

// ---- agent tasks (the runtime owns every run; a client only lists and steers them)
public sealed record RunActionBody(int Ref, string Action, string? Text = null);

public sealed record RunDto(
    int Ref, string Goal, string Status, string Origin, int StepsDone, int StepsTotal, string? CurrentStep, string? Question, string? LastEvent, string? Result);

public sealed record RunListDto(IReadOnlyList<RunDto> Items);

/// <summary>A domain-significant scheduling event (never a timer tick): created, paused, due, delivered, failed, skipped ...</summary>
public sealed record ScheduleEventDto(string Kind, int Ref, string Title, string? Detail, bool Late);

/// <summary>A reminder that reached the owner (shown in the Activity feed and as a notification).</summary>
public sealed record ReminderEvent(string OccurrenceId, int Ref, string Title, bool Late, string ScheduledUtc);

// ---- personal agent (the runtime owns the structured context; a client reads it and asks for a few actions)
public sealed record AgentNameBody(string Name);

public sealed record AgentRefBody(int Ref);

public sealed record AgentReplyDto(bool Ok, string Text);

public sealed record AgentItemDto(int Ref, string Title, string Detail, bool Flag);

public sealed record AgentSnapshotDto(
    string? Focus,
    IReadOnlyList<AgentItemDto> Projects,
    IReadOnlyList<AgentItemDto> Goals,
    IReadOnlyList<AgentItemDto> Loops,
    IReadOnlyList<AgentItemDto> Upcoming,
    string Brief);

/// <summary>One proactive notice (throttled by the runtime: never repeated within a day, a small daily budget).</summary>
public sealed record AgentNoticeEvent(string Text);

// ---- voice (the runtime owns the microphone, the speech providers and the speaker; a client only displays and sends controls)

/// <summary>A voice control from a client: enable, disable, sleep, wake, mute, unmute, ptt-start, ptt-stop, stop-speaking, or set (Value "key=value").</summary>
public sealed record VoiceCommandBody(string Action, string? Value = null);

/// <summary>
/// The voice runtime's state for a client's display and settings. It carries a short snippet of what was heard and said (only if the
/// owner allows it), health names, sanitized latencies and device names. It never carries audio, keys or provider endpoints.
/// </summary>
public sealed record VoiceDto(
    bool Available,
    string State,
    string Mode,
    string Overall,
    string WakeWord,
    string Vad,
    string Stt,
    string Tts,
    string Mic,
    string Speaker,
    string WakePhrase,
    string? Heard,
    string? Said,
    string? Notice,
    bool MicActive,
    bool PushToTalk,
    string? Microphone,
    string? SpeakerName,
    string Language,
    bool WakeWordEnabled,
    long WakeMs,
    long SttMs,
    long BrainMs,
    long TtsFirstAudioMs,
    long TurnMs,
    long BargeInMs,
    int Turns,
    int Interruptions,
    IReadOnlyList<string> Microphones,
    IReadOnlyList<string> Speakers);
