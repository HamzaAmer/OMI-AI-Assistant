using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Omi.Brain;
using Omi.Infrastructure.Computer;

namespace Omi.Shell;

public sealed class ShellCoreOptions
{
    public ProgressBoard? Progress { get; init; }

    /// <summary>Progress from somewhere that is not this process (the runtime). Takes precedence over <see cref="Progress"/>.</summary>
    public IProgressSource? ProgressSource { get; init; }

    /// <summary>The "About you" panel source. Takes precedence over <see cref="Memory"/>.</summary>
    public IMemoryPanel? MemoryPanel { get; init; }

    /// <summary>The "Tasks" panel source (reminders and scheduled commands). The runtime owns them.</summary>
    public IScheduleSource? Schedules { get; init; }

    /// <summary>The personal agent panel source (focus, goals, follow-ups, upcoming, brief). The runtime owns it.</summary>
    public IAgentSource? AgentSource { get; init; }

    /// <summary>The "Agent tasks" panel source (multi-step runs). The runtime owns them.</summary>
    public IRunSource? Runs { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public IStatusSource? Status { get; init; }

    public IAppSource? Apps { get; init; }

    /// <summary>Where the voice buttons send their controls (the runtime). Null: the voice controls do nothing.</summary>
    public IVoiceControl? VoiceControl { get; init; }

    /// <summary>
    /// Runs one registry tool through the normal protected path (used only for the shell's low-risk quick actions: focus, minimize,
    /// maximize, open a folder). It is never given a way to approve anything.
    /// </summary>
    public Func<string, string, CancellationToken, Task<ToolResult>>? RunTool { get; init; }

    /// <summary>Personal memory, shown in the "About you" panel. The shell reads and forgets through the same service as every transport.</summary>
    public Omi.Memory.PersonalMemory? Memory { get; init; }

    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>The window list is the expensive read, so it is taken on every Nth status round (and after any command finishes).</summary>
    public int AppsEveryRounds { get; init; } = 3;

    /// <summary>The slow device values (battery, connectivity, brightness) are read on every Nth status round (and after any command).</summary>
    public int FullStatusEveryRounds { get; init; } = 8;
}

/// <summary>
/// The presentation heart of the desktop shell. It owns no authority: commands are submitted to the SAME scheduler and Brain that
/// Telegram uses, lifecycle comes from the Brain's read-only observer, and approvals come from the shared approval authority. It turns
/// those facts into view-models (conversation, tasks, status, activity) and never completes anything itself: a command is "completed"
/// only when the Brain reports it so.
/// </summary>
public sealed class ShellCore : Observable, IBrainObserver, IDisposable
{
    public const int MaxActivity = 20;
    public const int MaxConversation = 300;

    private static readonly AsyncLocal<CommandViewModel?> Pending = new();

    private readonly IRuntimeBrain _brain;
    private readonly ICommandSubmitter _submitter;
    private readonly IApprovalAuthority _approvals;
    private readonly IMemoryPanel? _memory;
    private readonly IProgressSource? _progress;
    private readonly IShellDispatcher _ui;
    private readonly ShellCoreOptions _options;
    private readonly ConcurrentDictionary<string, CommandViewModel> _byBrainId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CommandViewModel> _byApproval = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ToolSafety> _safety = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private OrbState _orb = OrbState.Idle;
    private AiAvailability _ai = AiAvailability.Available;
    private TelegramStatus _telegram = TelegramStatus.NotConfigured;
    private bool _online = true;
    private bool _active = true;
    private DateTimeOffset _errorUntil = DateTimeOffset.MinValue;
    private int _statusRound;
    private int _nudge;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    /// <summary>The in-process shell: it runs commands on this Brain and scheduler.</summary>
    public ShellCore(BrainService brain, CommandScheduler scheduler, IApprovalAuthority approvals, IShellDispatcher ui, ShellCoreOptions? options = null)
        : this(new LocalRuntimeBrain(brain), new SchedulerSubmitter(scheduler), approvals, ui, options)
    {
    }

    /// <summary>The general shell: any runtime that can take requests and report their lifecycle (in-process or the always-on one).</summary>
    public ShellCore(IRuntimeBrain brain, ICommandSubmitter submitter, IApprovalAuthority approvals, IShellDispatcher ui, ShellCoreOptions? options = null)
    {
        _brain = brain;
        _submitter = submitter;
        _approvals = approvals;
        _ui = ui;
        _options = options ?? new ShellCoreOptions();
        _memory = _options.MemoryPanel ?? (_options.Memory is { } service ? new LocalMemoryPanel(service) : null);
        _progress = _options.ProgressSource ?? (_options.Progress is { } board ? new BoardProgressSource(board) : null);
        brain.Observer = this;
        approvals.Raised += OnApprovalRaised;
        approvals.Resolved += OnApprovalResolved;
        if (_memory is not null)
        {
            _memory.Changed += RefreshMemory;
            RefreshMemory();
        }

        if (_options.Schedules is { } schedules)
        {
            schedules.Changed += RefreshSchedules;
            schedules.ReminderDue += OnReminderDue;
            RefreshSchedules();
        }

        if (_options.Runs is { } runs)
        {
            runs.Changed += RefreshRuns;
            RefreshRuns();
        }

        if (_options.AgentSource is { } agentSource)
        {
            agentSource.Changed += RefreshAgent;
            agentSource.NoticeRaised += OnAgentNotice;
            RefreshAgent();
        }
    }

    /// <summary>True when the runtime offers the personal agent, so the Focus panel is shown.</summary>
    public bool AgentEnabled => _options.AgentSource is not null;

    public AgentPanelViewModel Agent { get; } = new();

    public void RefreshAgent()
    {
        if (_options.AgentSource is not { } source || source.Current() is not { } snapshot)
        {
            return;
        }

        _ui.Post(() =>
        {
            Agent.Focus = snapshot.Focus is { Length: > 0 } f ? f : "No current focus";
            Agent.Brief = snapshot.Brief;
            Replace(Agent.Projects, snapshot.Projects.Select(p => new AgentItemViewModel(
                p.Ref, p.Title, p.Detail + (p.Flag ? " ★" : string.Empty), new RelayCommand(_ => _ = source.SetFocusAsync(p.Title)))));
            Replace(Agent.Goals, snapshot.Goals.Select(g => new AgentItemViewModel(g.Ref, g.Title, g.Detail, null)));
            Replace(Agent.Loops, snapshot.Loops.Select(l => new AgentItemViewModel(
                l.Ref, l.Title, l.Detail + (l.Flag ? " — overdue" : string.Empty), new RelayCommand(_ => _ = source.ResolveLoopAsync(l.Ref)))));
            Replace(Agent.Upcoming, snapshot.Upcoming.Select(u => new AgentItemViewModel(u.Ref, u.Title, u.Detail, null)));
        });
    }

    private static void Replace(ObservableCollection<AgentItemViewModel> target, IEnumerable<AgentItemViewModel> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    // A proactive notice (throttled by the runtime) becomes one Activity entry; it never triggers anything.
    private void OnAgentNotice(string text) => _ui.Post(() =>
    {
        Activity.Insert(0, new ActivityItem("• " + Plain(text), true, _options.Time.GetUtcNow()));
        while (Activity.Count > MaxActivity)
        {
            Activity.RemoveAt(Activity.Count - 1);
        }
    });

    /// <summary>The runtime's agent tasks (multi-step runs), newest first (none when empty).</summary>
    public ObservableCollection<RunItemViewModel> AgentRuns { get; } = [];

    /// <summary>True when the runtime offers agent tasks, so the Agent tasks panel is shown.</summary>
    public bool RunsEnabled => _options.Runs is not null;

    public void RefreshRuns()
    {
        if (_options.Runs is not { } source)
        {
            return;
        }

        List<RunItemViewModel> items;
        try
        {
            items = [.. source.Items().Select(r => new RunItemViewModel(r,
                new RelayCommand(_ => _ = source.ActAsync(r.Ref, r.Status == "Paused" ? "resume" : "pause"), _ => r.Status is not ("Completed" or "Failed" or "Cancelled")),
                new RelayCommand(_ => _ = source.ActAsync(r.Ref, "cancel"), _ => r.Status is not ("Completed" or "Failed" or "Cancelled"))))];
        }
        catch (Exception)
        {
            return;
        }

        _ui.Post(() =>
        {
            AgentRuns.Clear();
            foreach (var item in items)
            {
                AgentRuns.Add(item);
            }
        });
    }

    /// <summary>The runtime's reminders and scheduled commands (none when empty).</summary>
    public ObservableCollection<ScheduleItemViewModel> Schedules { get; } = [];

    /// <summary>True when the runtime offers scheduling, so the Tasks panel is shown.</summary>
    public bool SchedulesEnabled => _options.Schedules is not null;

    public void RefreshSchedules()
    {
        if (_options.Schedules is not { } source)
        {
            return;
        }

        List<ScheduleItemViewModel> items;
        try
        {
            items = [.. source.Items().Select(r => new ScheduleItemViewModel(r,
                new RelayCommand(_ => _ = source.ActAsync(r.Ref, r.Status == "Paused" ? "resume" : "pause"), _ => r.Status is "Active" or "Paused"),
                new RelayCommand(_ => _ = source.ActAsync(r.Ref, "cancel"), _ => r.Status is "Active" or "Paused"),
                new RelayCommand(_ => _ = source.ActAsync(r.Ref, "run_now"), _ => r.Status is not "Cancelled")))];
        }
        catch (Exception)
        {
            return;
        }

        _ui.Post(() =>
        {
            Schedules.Clear();
            foreach (var item in items)
            {
                Schedules.Add(item);
            }
        });
    }

    // A reminder that reached the owner becomes an Activity entry (and the window may notify) - once, even after a reconnect.
    private void OnReminderDue(ReminderNote note) => _ui.Post(() =>
    {
        Activity.Insert(0, new ActivityItem(
            (note.Late ? "âڈ° (late) " : "âڈ° ") + Plain(note.Title), true, _options.Time.GetUtcNow()));
        while (Activity.Count > MaxActivity)
        {
            Activity.RemoveAt(Activity.Count - 1);
        }

        ReminderShown?.Invoke(note);
    });

    /// <summary>Raised on the UI thread when a reminder arrives (the window shows a notification).</summary>
    public event Action<ReminderNote>? ReminderShown;

    public ObservableCollection<CommandViewModel> Conversation { get; } = [];

    public ObservableCollection<ActiveTaskItem> Tasks { get; } = [];

    public ObservableCollection<ActivityItem> Activity { get; } = [];

    public ObservableCollection<AppItem> Apps { get; } = [];

    /// <summary>What OMI remembers about the owner, grouped by category (empty when nothing is stored).</summary>
    public ObservableCollection<MemoryGroupViewModel> MemoryGroups { get; } = [];

    /// <summary>Re-reads personal memory into <see cref="MemoryGroups"/>. Called when memory changes, from any transport.</summary>
    public void RefreshMemory()
    {
        if (_memory is null)
        {
            return;
        }

        List<MemoryRow> records;
        try
        {
            records = [.. _memory.Items()];
        }
        catch (Exception)
        {
            return;
        }

        var groups = records
            .GroupBy(r => r.Category)
            .OrderBy(g => g.Key)
            .Select(g => new MemoryGroupViewModel(
                MemoryWords.Category(g.Key, false),
                [.. g.Select(r => new MemoryItemViewModel(
                    MemoryWords.Label(r.Key, false),
                    r.Value,
                    new RelayCommand(_ => ForgetMemory(r.Category, r.Key))))]))
            .ToList();
        _ui.Post(() =>
        {
            MemoryGroups.Clear();
            foreach (var group in groups)
            {
                MemoryGroups.Add(group);
            }
        });
    }

    private void ForgetMemory(Omi.Memory.MemoryCategory category, string key)
    {
        // One specific item the owner pointed at: the same service and rules as "forget" from any transport.
        _memory?.Forget(category, key);
    }

    public StatusViewModel Status { get; } = new();

    public OrbState Orb
    {
        get => _orb;
        private set => Set(ref _orb, value);
    }

    public AiAvailability Ai
    {
        get => _ai;
        private set
        {
            if (Set(ref _ai, value))
            {
                Raise(nameof(AiText));
            }
        }
    }

    public TelegramStatus Telegram
    {
        get => _telegram;
        private set
        {
            if (Set(ref _telegram, value))
            {
                Raise(nameof(TelegramText));
            }
        }
    }

    /// <summary>The latest sanitized provider diagnostic line (already free of keys and raw errors); empty until one arrives.</summary>
    public string ProviderNote
    {
        get => _providerNote;
        private set => Set(ref _providerNote, value);
    }

    private string _providerNote = string.Empty;

    public string AiText => Ai switch
    {
        AiAvailability.Available => "AI · available",
        AiAvailability.Degraded => "AI · degraded",
        _ => "AI · unavailable",
    };

    public string TelegramText => Telegram switch
    {
        TelegramStatus.Connected => "Telegram · connected",
        TelegramStatus.Connecting => "Telegram · connecting",
        TelegramStatus.Disconnected => "Telegram · disconnected",
        _ => "Telegram · not configured",
    };

    public bool IsOnline
    {
        get => _online;
        private set
        {
            if (Set(ref _online, value))
            {
                UpdateOrb();
            }
        }
    }

    private Omi.Ipc.VoiceDto? _voice;

    /// <summary>True once the runtime reports a voice runtime: the voice controls are shown only then.</summary>
    public bool VoiceAvailable => _voice is { Available: true };

    public bool VoiceEnabled => _voice is { } v && v.Mode != "Off";

    public bool VoiceMuted => _voice is { Mode: "Mute" };

    public bool VoiceSleeping => _voice is { Mode: "Sleep" };

    public bool VoiceTalking => _voice is { PushToTalk: true };

    public string VoiceStateText => _voice switch
    {
        null => "Voice · not available",
        { Mode: "Off" } => "Voice · off",
        { State: "Muted" } => "Voice · muted",
        { Stt: "Unavailable" } => "Voice · speech recognition is not set up (voice provider key)",
        { State: "Sleeping" } => "Voice · sleeping (say the wake word)",
        { State: "WakeListening" or "Listening", Stt: "Degraded" } => "Voice · ready, but speech recognition reported a problem (see the line below)",
        { State: "WakeListening" or "Listening", Tts: "Degraded" } => "Voice · ready, but speech output reported a problem (answers stay on screen)",
        { State: "WakeListening" } => $"Voice · ready (hold the talk button, or say \"{_voice.WakePhrase}\")",
        { State: "Listening" } => "Voice · listening…",
        { State: "SpeechDetected" } => "Voice · hearing you…",
        { State: "Transcribing" } => "Voice · transcribing…",
        { State: "Thinking" } => "Voice · thinking…",
        { State: "AwaitingApproval" } => "Voice · waiting for your yes or no",
        { State: "Speaking" } => "Voice · speaking…",
        { State: "Interrupted" } => "Voice · interrupted",
        { State: "Error" } => "Voice · problem",
        { State: "Recovering" } => "Voice · reconnecting…",
        _ => "Voice",
    };

    /// <summary>What was heard, what was said and any notice, as one short line.</summary>
    public string VoiceLine => _voice is null
        ? string.Empty
        : _voice.Notice is { Length: > 0 } notice ? notice
        : _voice.Heard is { Length: > 0 } heard ? "“" + heard + "”"
        : string.Empty;

    /// <summary>What OMI last said aloud (a short snippet, only when the owner allows transcripts).</summary>
    public string VoiceSaid => _voice?.Said is { Length: > 0 } said ? "OMI: " + said : string.Empty;

    public bool VoiceSpeaking => _voice is { State: "Speaking" };

    public string VoiceHealthText => _voice is null ? string.Empty : $"{_voice.Overall} · mic {_voice.Mic} · speaker {_voice.Speaker} · STT {_voice.Stt} · TTS {_voice.Tts} · wake {_voice.WakeWord}";

    public Omi.Ipc.VoiceDto? Voice => _voice;

    /// <summary>The runtime's voice state arrived (or changed). The shell only shows it.</summary>
    public void SetVoice(Omi.Ipc.VoiceDto voice) => _ui.Post(() =>
    {
        _voice = voice;
        Raise(nameof(Voice));
        Raise(nameof(VoiceAvailable));
        Raise(nameof(VoiceEnabled));
        Raise(nameof(VoiceMuted));
        Raise(nameof(VoiceSleeping));
        Raise(nameof(VoiceTalking));
        Raise(nameof(VoiceStateText));
        Raise(nameof(VoiceLine));
        Raise(nameof(VoiceSaid));
        Raise(nameof(VoiceSpeaking));
        Raise(nameof(VoiceHealthText));
        UpdateOrb();
    });

    /// <summary>A voice button: enable, disable, sleep, mute, unmute, ptt-start, ptt-stop, stop-speaking, or set with "key=value".</summary>
    public void VoiceCommand(string action, string? value = null) => _options.VoiceControl?.Send(action, value);

    /// <summary>True when personal memory is available, so the "About you" panel (and its import) is shown.</summary>
    public bool MemoryEnabled => _memory is not null;

    private MemoryImportPreview? _importPreview;

    /// <summary>The profile import the owner is reviewing, or null. It is read-only until the owner confirms and approves.</summary>
    public MemoryImportPreview? ImportPreview
    {
        get => _importPreview;
        private set
        {
            if (Set(ref _importPreview, value))
            {
                Raise(nameof(ImportOpen));
            }
        }
    }

    public bool ImportOpen => _importPreview is not null;

    /// <summary>Reads and checks a profile file locally and shows what it would do. Nothing is stored and no model is involved.</summary>
    public void PrepareImport(string path)
    {
        if (_memory is null)
        {
            return;
        }

        CancelImport();
        var name = Path.GetFileName(path);
        MemoryImportPreview preview;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                preview = MemoryImportPreview.Failed(name, "The file was not found.");
            }
            else if (info.Length > Omi.Memory.MemoryImportParser.MaxFileCharacters * 4L)
            {
                preview = MemoryImportPreview.Failed(name, "The file is too large for a memory profile.");
            }
            else
            {
                // The file is only read here; parsing, policy and planning happen where the memory lives.
                preview = _memory.Prepare(name, File.ReadAllText(path));
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            preview = MemoryImportPreview.Failed(name, "The file could not be read.");
        }
        catch (RuntimeUnavailableException)
        {
            preview = MemoryImportPreview.Failed(name, "OMI is not running. Start the runtime and try again.");
        }

        _ui.Post(() => ImportPreview = preview);
    }

    public void CancelImport()
    {
        if (_importPreview?.Token is { } token)
        {
            _memory?.Discard(token);
        }

        _ui.Post(() => ImportPreview = null);
    }

    /// <summary>
    /// The owner pressed Import. The write still needs the owner's approval: it goes through the same approval gate, card and audit as
    /// any consequential action, and nothing is stored until it is approved.
    /// </summary>
    public CommandViewModel? ConfirmImport()
    {
        if (_importPreview is not { Token: { } token } preview)
        {
            return null;
        }

        var vm = new CommandViewModel("Import profile: " + preview.FileName, CommandOrigin.Desktop, _options.Time.GetUtcNow());
        _ui.Post(() =>
        {
            ImportPreview = null;
            Conversation.Add(vm);
            while (Conversation.Count > MaxConversation)
            {
                Conversation.RemoveAt(0);
            }

            UpdateOrb();
        });

        var cancelImport = _submitter.Submit(async cancellation =>
        {
            using var origin = CommandOrigin.Begin(CommandOrigin.Desktop);
            Pending.Value = vm;
            try
            {
                await _brain.InvokeToolAsync("Import profile", Omi.Brain.MemoryTools.Import, System.Text.Json.JsonSerializer.Serialize(new { token }), cancellation);
            }
            catch (OperationCanceledException)
            {
                Finish(vm, CommandPhase.Cancelled, null);
            }
            catch (RuntimeUnavailableException offline)
            {
                Finish(vm, CommandPhase.Failed, offline.Message);
            }
            catch (Exception)
            {
                Finish(vm, CommandPhase.Failed, "The import could not be completed. Nothing was changed.");
            }
            finally
            {
                Pending.Value = null;
            }
        });
        vm.CancelAction = cancelImport;
        return vm;
    }

    // ------------------------------------------------------------------ owner input

    /// <summary>
    /// Accepts a command at once and returns its view-model. Many can run together, finish out of order, and wait for approval without
    /// blocking anything: it goes to the same scheduler as every other transport.
    /// </summary>
    public CommandViewModel Submit(string text, IReadOnlyList<string>? attachments = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var shown = text.Trim();
        var message = shown;
        if (attachments is { Count: > 0 })
        {
            // An attachment is only an explicit reference the owner chose: the exact path travels with the command as text. Nothing
            // is read or uploaded here; the same policy and bounded reads apply when a tool looks at it.
            message += "\n\n" + string.Join("\n", attachments.Select(a => "Attached file (chosen by the owner): " + a));
            shown += "\n" + string.Join("\n", attachments.Select(a => "📎 " + Path.GetFileName(a)));
        }

        var vm = new CommandViewModel(shown, CommandOrigin.Desktop, _options.Time.GetUtcNow());
        _ui.Post(() =>
        {
            Conversation.Add(vm);
            while (Conversation.Count > MaxConversation)
            {
                Conversation.RemoveAt(0);
            }

            UpdateOrb();
        });

        var cancelCommand = _submitter.Submit(async token =>
        {
            using var origin = CommandOrigin.Begin(CommandOrigin.Desktop);
            Pending.Value = vm;
            try
            {
                await _brain.RespondAsync(message, token);
            }
            catch (OperationCanceledException)
            {
                Finish(vm, CommandPhase.Cancelled, null);
            }
            catch (RuntimeUnavailableException offline)
            {
                // The runtime itself is away: say so, and do not blame the AI provider.
                Finish(vm, CommandPhase.Failed, offline.Message);
            }
            catch (Exception)
            {
                Finish(vm, CommandPhase.Failed, FriendlyUnavailable);
                MarkAi(AiAvailability.Unavailable);
            }
            finally
            {
                Pending.Value = null;
            }
        });
        vm.CancelAction = cancelCommand;
        return vm;
    }

    public const string FriendlyDoneButUnavailable =
        "The action was carried out, but I could not finish the reply (AI provider temporarily unavailable) · تم تنفيذ الإجراء لكن تعذّر إكمال الرد.";

    // The same two sentences the Brain gives Telegram: one neutral message for a failed model call on every surface.
    public const string FriendlyUnavailable = BrainService.ModelUnavailableEnglish + " · " + BrainService.ModelUnavailableArabic;

    /// <summary>A shell quick action (focus, minimize, maximize, open folder, reveal). Low-risk tools only; anything else is refused.</summary>
    public async Task<bool> RunQuickActionAsync(string tool, string argumentsJson, CancellationToken cancellationToken = default)
    {
        if (_options.RunTool is null || tool is not ("focus_window" or "minimize_window" or "maximize_window" or "restore_window" or "fs_open"))
        {
            return false;
        }

        var result = await _options.RunTool(tool, argumentsJson, cancellationToken);
        return result.Success;
    }

    // ------------------------------------------------------------------ Brain observer

    void IBrainObserver.CommandStarted(string commandId, string text, string? origin)
    {
        var vm = Pending.Value;
        if (vm is null)
        {
            // A command from another transport (Telegram): the desktop shows it too, labelled by where it came from.
            vm = new CommandViewModel(text, origin ?? CommandOrigin.Telegram, _options.Time.GetUtcNow());
            var remote = vm;
            _ui.Post(() => Conversation.Add(remote));
        }

        vm.BrainCommandId = commandId;
        _byBrainId[commandId] = vm;
        // The command stays Accepted: "Thinking" is shown only when a model is really asked (Thinking event), so an instant
        // command goes Accepted → Executing → Done and never claims to think.
        _ui.Post(UpdateOrb);
    }

    void IBrainObserver.Thinking(string commandId)
    {
        if (_byBrainId.TryGetValue(commandId, out var vm))
        {
            _ui.Post(() =>
            {
                if (vm.Phase is not CommandPhase.WaitingApproval && !vm.IsFinished)
                {
                    vm.Phase = CommandPhase.Thinking;
                    vm.Activity = null;
                }

                UpdateOrb();
            });
        }
    }

    void IBrainObserver.ToolStarted(string commandId, string tool, string description, ToolSafety safety)
    {
        _safety[commandId] = safety;
        if (_byBrainId.TryGetValue(commandId, out var vm))
        {
            _ui.Post(() =>
            {
                if (vm.Phase is not CommandPhase.WaitingApproval && !vm.IsFinished)
                {
                    vm.Phase = CommandPhase.Executing;
                }

                vm.Activity = Plain(description);
                UpdateOrb();
            });
        }
    }

    void IBrainObserver.ToolFinished(string commandId, string tool, string description, bool success, string content)
    {
        if (!_byBrainId.TryGetValue(commandId, out var vm))
        {
            return;
        }

        var presented = ResultPresenter.Present(tool, content);
        // A change is anything the registry did not classify as a plain read: the Brain's own classification, not a list of names.
        var isChange = _safety.TryRemove(commandId, out var safety) && safety != ToolSafety.ReadOnlySafe;
        _ui.Post(() =>
        {
            if (presented.Files.Count > 0)
            {
                vm.Files.Clear();
                foreach (var file in presented.Files)
                {
                    vm.Files.Add(file);
                }
            }

            if (presented.ScreenshotPath is not null)
            {
                vm.ScreenshotPath = presented.ScreenshotPath;
            }

            if (isChange && success)
            {
                vm.ChangesDone++;
            }

            if (isChange)
            {
                Activity.Insert(0, new ActivityItem(Plain(description) + (success ? string.Empty : " — failed"), success, _options.Time.GetUtcNow()));
                while (Activity.Count > MaxActivity)
                {
                    Activity.RemoveAt(Activity.Count - 1);
                }
            }

            vm.Activity = null;
            UpdateOrb();
        });
    }

    void IBrainObserver.CommandFinished(string commandId, BrainReply reply)
    {
        if (!_byBrainId.TryGetValue(commandId, out var vm))
        {
            return;
        }

        if (reply.Route is "local" or "batch")
        {
            // An instant command: no model was asked, so it neither promotes nor demotes the AI status.
            Finish(vm, reply.LocalToolSucceeded == false ? CommandPhase.Failed : CommandPhase.Completed, reply.Text);
        }
        else if (reply.Failed)
        {
            MarkAi(AiAvailability.Unavailable);
            Finish(vm, CommandPhase.Failed, vm.ChangesDone > 0 ? FriendlyDoneButUnavailable : FriendlyUnavailable);
        }
        else
        {
            MarkAi(Ai == AiAvailability.Unavailable ? AiAvailability.Available : Ai);
            Finish(vm, CommandPhase.Completed, reply.Text);
        }

        _byBrainId.TryRemove(commandId, out _);

        // A finished command may have changed windows, volume or brightness: the next round reads everything.
        Interlocked.Exchange(ref _nudge, 1);
        if (_options.Status is not null)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(1200);
                await RefreshAsync();
            });
        }
    }

    private void Finish(CommandViewModel vm, CommandPhase phase, string? reply)
    {
        _ui.Post(() =>
        {
            foreach (var card in vm.Approvals.Where(a => a.IsPending))
            {
                card.Resolve(ApprovalCardState.Expired);
            }

            vm.Activity = null;
            vm.ProgressPercent = null;
            vm.ProgressText = null;
            if (reply is not null)
            {
                vm.Reply = reply;
            }

            vm.Phase = phase;
            if (phase == CommandPhase.Failed)
            {
                _errorUntil = _options.Time.GetUtcNow() + TimeSpan.FromSeconds(3);
            }

            RebuildTasks();
            UpdateOrb();
        });
    }

    // ------------------------------------------------------------------ approvals (shared authority)

    private void OnApprovalRaised(ApprovalRaised raised)
    {
        _ui.Post(() =>
        {
            CommandViewModel? vm = null;
            var known = !string.IsNullOrEmpty(raised.CommandId) && _byBrainId.TryGetValue(raised.CommandId, out vm);
            var card = new ApprovalCardViewModel(
                raised.Id, raised.Summary, ApprovalWording.WarningFor(raised.Summary), raised.ExpiresAt, _approvals.Decide, vm?.OwnerRtl ?? false);
            if (known && vm is not null)
            {
                _byApproval[raised.Id] = vm;
                vm.Approvals.Add(card);
                vm.Phase = CommandPhase.WaitingApproval;
            }
            else
            {
                // An approval whose command this shell has not seen: still shown, so no request is ever hidden from the owner.
                var orphan = new CommandViewModel(raised.Summary, "approval", _options.Time.GetUtcNow()) { Phase = CommandPhase.WaitingApproval };
                orphan.Approvals.Add(card);
                _byApproval[raised.Id] = orphan;
                Conversation.Add(orphan);
            }

            UpdateOrb();
            RebuildTasks();
        });
    }

    private void OnApprovalResolved(string id, ApprovalCardState state)
    {
        _ui.Post(() =>
        {
            if (_byApproval.TryRemove(id, out var vm))
            {
                foreach (var card in vm.Approvals.Where(c => c.Id == id))
                {
                    card.Resolve(state);
                }

                if (vm.Phase == CommandPhase.WaitingApproval && !vm.Approvals.Any(a => a.IsPending))
                {
                    vm.Phase = vm.BrainCommandId is null ? CommandPhase.Completed : CommandPhase.Executing;
                }
            }

            UpdateOrb();
            RebuildTasks();
        });
    }

    // ------------------------------------------------------------------ connection state

    public void SetTelegram(TelegramStatus status) => _ui.Post(() => Telegram = status);

    public void SetOnline(bool online) => _ui.Post(() => IsOnline = online);

    /// <summary>One sanitized diagnostic line from the provider failover, used only to color the compact AI status.</summary>
    public void NoteProviderLine(string line)
    {
        _ui.Post(() => ProviderNote = line.Length > 160 ? line[..160] : line);
        if (line.Contains("answered by none", StringComparison.OrdinalIgnoreCase))
        {
            MarkAi(AiAvailability.Unavailable);
        }
        else if (line.Contains("->", StringComparison.Ordinal) || line.Contains("resting", StringComparison.OrdinalIgnoreCase))
        {
            MarkAi(AiAvailability.Degraded);
        }
        else if (line.Contains("ok;", StringComparison.OrdinalIgnoreCase))
        {
            MarkAi(AiAvailability.Available);
        }
    }

    private void MarkAi(AiAvailability state) => _ui.Post(() => Ai = state);

    // ------------------------------------------------------------------ live panels

    /// <summary>Starts the bounded refresh loops. Status is read every few seconds, only while the window is active.</summary>
    public void Start()
    {
        _ = Task.Run(() => LoopAsync(_stop.Token));
        _ = Task.Run(() => TickAsync(_stop.Token));
    }

    // Elapsed time and real progress move every second, but only while something is running.
    private async Task TickAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (_active)
                {
                    _ui.Post(() =>
                    {
                        if (Conversation.Any(c => c.IsRunning))
                        {
                            RebuildTasks();
                        }
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    public void SetActive(bool active) => _active = active;

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.StatusInterval);
        try
        {
            do
            {
                if (_active)
                {
                    await RefreshAsync(cancellationToken);
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>One refresh of status, apps and the task list. Exposed so tests and the window can ask for it directly.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        // One refresh at a time: a round that arrives while another is running is simply skipped.
        if (!await _refreshGate.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            await RefreshCoreAsync(cancellationToken);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task RefreshCoreAsync(CancellationToken cancellationToken)
    {
        var round = _statusRound++;
        var nudged = Interlocked.Exchange(ref _nudge, 0) == 1;
        if (_options.Status is not null)
        {
            try
            {
                var snapshot = await _options.Status.ReadAsync(nudged || round % _options.FullStatusEveryRounds == 0, cancellationToken);
                _ui.Post(() => Status.Apply(snapshot));
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                // A failing status read leaves the last values; the rest of the shell is unaffected.
            }
        }

        if (_options.Apps is not null && (nudged || round % _options.AppsEveryRounds == 0))
        {
            try
            {
                var apps = _options.Apps.Read();
                _ui.Post(() => Replace(Apps, apps));
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                // Same: the panel keeps its last list.
            }
        }

        _ui.Post(RebuildTasks);
    }

    private void RebuildTasks()
    {
        var now = _options.Time.GetUtcNow();
        var active = _progress?.Active() ?? [];
        var tasks = new List<ActiveTaskItem>();
        foreach (var vm in Conversation.Where(c => c.IsRunning))
        {
            var progress = vm.BrainCommandId is null ? null : active.FirstOrDefault(p => p.CommandId == vm.BrainCommandId);
            vm.ProgressPercent = progress?.Percent;
            vm.ProgressText = progress?.Text;
            var waiting = vm.Phase == CommandPhase.WaitingApproval;
            var detail = waiting ? vm.PhaseText : vm.Activity ?? vm.PhaseText;
            tasks.Add(new ActiveTaskItem(
                vm.BrainCommandId ?? vm.StartedAt.ToUnixTimeMilliseconds().ToString(),
                Short(vm.OwnerText),
                progress is null ? detail : progress.Text,
                progress?.Percent,
                Elapsed(now - vm.StartedAt),
                waiting));
        }

        // Operations with no command of their own (none today) would be shown too, so no real work is hidden.
        foreach (var progress in active.Where(p => p.CommandId is null || !_byBrainId.ContainsKey(p.CommandId)))
        {
            tasks.Add(new ActiveTaskItem(progress.Id, progress.Verb, progress.Text, progress.Percent, string.Empty, false));
        }

        Replace(Tasks, tasks);
    }

    private void UpdateOrb()
    {
        var now = _options.Time.GetUtcNow();
        var running = Conversation.Where(c => c.IsRunning).ToList();
        Orb = !_online ? OrbState.Offline
            : _errorUntil > now ? OrbState.Error
            : running.Any(c => c.Phase == CommandPhase.WaitingApproval) ? OrbState.WaitingApproval
            : running.Any(c => c.Phase == CommandPhase.Executing) ? OrbState.Executing
            : running.Count > 0 ? OrbState.Thinking
            : _voice is { Mode: not ("Off" or "Mute") } voice ? voice.State switch
            {
                "Listening" or "SpeechDetected" or "Interrupted" => OrbState.Listening,
                "Transcribing" => OrbState.Transcribing,
                "Speaking" => OrbState.Speaking,
                "Thinking" => OrbState.Thinking,
                "AwaitingApproval" => OrbState.WaitingApproval,
                _ => OrbState.Idle,
            }
            : OrbState.Idle;
        if (Orb == OrbState.Error)
        {
            _ = Task.Delay(TimeSpan.FromSeconds(3.2)).ContinueWith(_ => _ui.Post(UpdateOrb), TaskScheduler.Default);
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        if (target.Count == items.Count && target.SequenceEqual(items))
        {
            return;
        }

        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    private static string Plain(string description) => description.Trim().TrimEnd('?', '.');

    private static string Short(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length > 48 ? line[..48] + "…" : line;
    }

    private static string Elapsed(TimeSpan span) =>
        span.TotalSeconds < 60 ? $"{(int)span.TotalSeconds}s" : $"{(int)span.TotalMinutes}m {span.Seconds:00}s";

    public void Dispose()
    {
        _stop.Cancel();
        _brain.Observer = null;
        _approvals.Raised -= OnApprovalRaised;
        _approvals.Resolved -= OnApprovalResolved;
        _stop.Dispose();
    }
}
