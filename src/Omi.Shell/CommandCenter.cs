using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Omi.Shell;

/// <summary>The secondary workspaces the left command rail switches between. Home is the dashboard around the OMI Core.</summary>
public enum CommandModule
{
    Home,
    Agents,
    Applications,
    Files,
    Browser,
    Schedules,
    Memory,
    System,
    Settings,
}

/// <summary>How much room the window has; the Home side columns are hidden at Compact and widen at Wide.</summary>
public enum LayoutMode
{
    Compact,
    Regular,
    Wide,
}

/// <summary>One system reading for the right rail. Percent is null for readings that are text only (Wi-Fi).</summary>
public sealed record MeterViewModel(string Key, string Label, double? Percent, string Text, IReadOnlyList<double> History)
{
    /// <summary>A sparkline is drawn only from real samples taken while the window was open; never from invented points.</summary>
    public bool HasHistory => History.Count >= CommandCenterViewModel.MinSparkSamples;

    /// <summary>Load readings (CPU, memory, storage) are drawn as full-width bars; the rest are small environment cards.</summary>
    public bool IsLoad => Key is "cpu" or "ram" or "storage";
}

/// <summary>One line of the compact personal context (focus, next action, goal, loops, identity).</summary>
public sealed record ContextLine(string Label, string Value);

/// <summary>
/// What the Command Center screen shows beyond the shell core: the selected module, the single OMI Core status, every pending
/// approval in one place, the compact personal context, the memory search, real telemetry meters and the responsive layout mode.
/// It only reads and re-shapes the shell's state; it executes nothing (the one action, <see cref="CoreActivate"/>, sends the same voice
/// control the voice buttons send).
/// </summary>
public sealed class CommandCenterViewModel : Observable, IDisposable
{
    public const int MinSparkSamples = 5;
    public const int MaxSamples = 40;
    public const double CompactWidth = 1000;
    public const double WideWidth = 1400;

    private readonly ShellCore _core;
    private readonly TimeProvider _time;
    private readonly List<double> _cpu = [];
    private readonly List<double> _ram = [];
    private readonly HashSet<CommandViewModel> _hooked = [];
    private readonly HashSet<ApprovalCardViewModel> _hookedCards = [];
    private CommandModule _module = CommandModule.Home;
    private LayoutMode _layout = LayoutMode.Regular;
    private string _memoryQuery = string.Empty;
    private bool _chatOpen;
    private bool _aiDetailsOpen;
    private string _clock = string.Empty;
    private string _date = string.Empty;

    public CommandCenterViewModel(ShellCore core, TimeProvider? time = null)
    {
        _core = core;
        _time = time ?? TimeProvider.System;
        SelectCommand = new RelayCommand(p =>
        {
            if (p is CommandModule module)
            {
                Module = module;
            }
            else if (p is string name && Enum.TryParse<CommandModule>(name, out var parsed))
            {
                Module = parsed;
            }
        });
        ToggleChatCommand = new RelayCommand(_ => ChatOpen = !ChatOpen);
        ToggleAiDetailsCommand = new RelayCommand(_ => AiDetailsOpen = !AiDetailsOpen);
        CoreActivateCommand = new RelayCommand(_ => CoreActivate());
        ToggleStandbyCommand = new RelayCommand(_ => ToggleStandby());
        core.PropertyChanged += OnCoreChanged;
        core.Status.PropertyChanged += (_, _) => SampleStatus();
        core.Conversation.CollectionChanged += OnConversationChanged;
        core.AgentRuns.CollectionChanged += (_, _) =>
        {
            Raise(nameof(ActiveRunCount));
            Raise(nameof(ActiveRunsText));
            Raise(nameof(AgentCountText));
            Raise(nameof(RunsEmptyText));
        };
        core.MemoryGroups.CollectionChanged += (_, _) => RebuildMemory();
        core.Agent.PropertyChanged += (_, _) => RebuildContext();
        foreach (var list in new INotifyCollectionChanged[] { core.Agent.Projects, core.Agent.Goals, core.Agent.Loops, core.Agent.Upcoming })
        {
            list.CollectionChanged += (_, _) => RebuildContext();
        }

        foreach (var command in core.Conversation)
        {
            Hook(command);
        }

        Tick();
        RebuildVoice();
        SampleStatus();
        RebuildApprovals();
        RebuildFiles();
        RebuildMemory();
    }

    // ------------------------------------------------------------------ navigation and layout

    public RelayCommand SelectCommand { get; }

    public RelayCommand ToggleChatCommand { get; }

    public RelayCommand ToggleAiDetailsCommand { get; }

    public RelayCommand CoreActivateCommand { get; }

    public CommandModule Module
    {
        get => _module;
        set
        {
            if (Set(ref _module, value))
            {
                Raise(nameof(IsHome));
                Raise(nameof(IsAgents));
                Raise(nameof(IsApplications));
                Raise(nameof(IsFiles));
                Raise(nameof(IsBrowser));
                Raise(nameof(IsSchedules));
                Raise(nameof(IsMemory));
                Raise(nameof(IsSystem));
                Raise(nameof(IsSettings));
            }
        }
    }

    public bool IsHome => Module == CommandModule.Home;

    public bool IsAgents => Module == CommandModule.Agents;

    public bool IsApplications => Module == CommandModule.Applications;

    public bool IsFiles => Module == CommandModule.Files;

    public bool IsBrowser => Module == CommandModule.Browser;

    public bool IsSchedules => Module == CommandModule.Schedules;

    public bool IsMemory => Module == CommandModule.Memory;

    public bool IsSystem => Module == CommandModule.System;

    /// <summary>Keys and accounts, backup and restore.</summary>
    public bool IsSettings => Module == CommandModule.Settings;

    public LayoutMode Layout
    {
        get => _layout;
        private set
        {
            if (Set(ref _layout, value))
            {
                Raise(nameof(ShowSidePanels));
                Raise(nameof(SidePanelWidth));
            }
        }
    }

    /// <summary>Home shows its left and right columns except in the narrowest window, where only the core and the command bar remain.</summary>
    public bool ShowSidePanels => Layout != LayoutMode.Compact;

    public double SidePanelWidth => Layout == LayoutMode.Wide ? 340 : 300;

    /// <summary>The window reports its width; the layout mode follows. Pure arithmetic over device-independent units, so it is the same on any DPI.</summary>
    public void SetWidth(double width) => Layout = width < CompactWidth ? LayoutMode.Compact : width < WideWidth ? LayoutMode.Regular : LayoutMode.Wide;

    /// <summary>The chat history lives in a collapsible workspace; it is never removed.</summary>
    public bool ChatOpen
    {
        get => _chatOpen;
        set => Set(ref _chatOpen, value);
    }

    // ------------------------------------------------------------------ top bar

    public string Clock => _clock;

    public string DateText => _date;

    /// <summary>Refreshes the local clock. The window calls it on a slow timer that stops while the window is hidden.</summary>
    public void Tick()
    {
        var now = _time.GetLocalNow();
        var clock = now.ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture);
        var date = now.ToString("ddd d MMM", System.Globalization.CultureInfo.CurrentCulture);
        if (clock != _clock || date != _date)
        {
            _clock = clock;
            _date = date;
            Raise(nameof(Clock));
            Raise(nameof(DateText));
        }

        // The session flags are cheap to re-read, and the runtime can turn them on at any time.
        Raise(nameof(MemoryStatusText));
    }

    public string AiDetail => (_core.Ai, string.IsNullOrEmpty(_core.ProviderNote)) switch
    {
        (AiAvailability.Available, true) => "Providers answering normally.",
        (AiAvailability.Degraded, true) => "Some providers are resting; OMI is using another one.",
        (AiAvailability.Unavailable, true) => "No AI provider is answering. Local commands still work.",
        _ => _core.ProviderNote,
    };

    public bool AiDetailsOpen
    {
        get => _aiDetailsOpen;
        set => Set(ref _aiDetailsOpen, value);
    }

    /// <summary>The sanitized provider diagnostic the runtime sent last. It never carries a key or a raw error.</summary>
    public string ProviderNote => _core.ProviderNote;

    /// <summary>True once the runtime has actually said something about routing. Before that there is nothing to show.</summary>
    public bool HasProviderNote => !string.IsNullOrWhiteSpace(_core.ProviderNote);

    /// <summary>How routing is doing right now, in words. This is the real availability, not a claim about a specific model.</summary>
    public string ProviderStatusText => _core.Ai switch
    {
        AiAvailability.Available => "Available",
        AiAvailability.Degraded => "Degraded",
        _ => "Unavailable",
    };

    public string RuntimeText => _core.IsOnline ? "Runtime · connected" : "Runtime · offline";

    public bool RuntimeOnline => _core.IsOnline;

    /// <summary>The runtime link in one word, for the top bar.</summary>
    public string RuntimeStatusText => _core.IsOnline ? "Online" : "Offline";

    /// <summary>The number of agent tasks that are running right now. It is a count, never a made-up one.</summary>
    public string AgentCountText => ActiveRunCount.ToString("00", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The number of approvals waiting for the owner.</summary>
    public string ApprovalCountText => PendingApprovalCount.ToString("00", System.Globalization.CultureInfo.InvariantCulture);

    public int ActiveRunCount => _core.AgentRuns.Count(r => r.IsLive);

    public string ActiveRunsText => ActiveRunCount == 0 ? string.Empty : ActiveRunCount == 1 ? "1 agent task" : ActiveRunCount + " agent tasks";

    /// <summary>The deliberate empty state of the Agent tasks list (empty once any run exists).</summary>
    public string RunsEmptyText => !_core.RunsEnabled
        ? "Agent tasks are not available in this session."
        : _core.AgentRuns.Count == 0 ? "No agent tasks yet. Ask OMI to work on a task and it appears here." : string.Empty;

    public int PendingApprovalCount => PendingApprovals.Count;

    public string PendingApprovalsText => PendingApprovalCount == 0 ? string.Empty : PendingApprovalCount == 1 ? "1 approval waiting" : PendingApprovalCount + " approvals waiting";

    // ------------------------------------------------------------------ voice (read-only summary of what the runtime reports)

    /// <summary>A short voice status for the top bar; the long explanation stays in the voice panel.</summary>
    public string VoiceChipText => _core.Voice switch
    {
        null or { Available: false } => "Voice · unavailable",
        { Mode: "Off" } => "Voice · off",
        { State: "Muted" } => "Voice · muted",
        { State: "Sleeping" } => "Voice · sleeping",
        { State: "Listening" or "SpeechDetected" } => "Voice · listening",
        { State: "Transcribing" } => "Voice · transcribing",
        { State: "Thinking" } => "Voice · thinking",
        { State: "AwaitingApproval" } => "Voice · waiting for yes/no",
        { State: "Speaking" } => "Voice · speaking",
        { State: "Error" } => "Voice · problem",
        { State: "Recovering" } => "Voice · reconnecting",
        _ => "Voice · ready",
    };

    /// <summary>The voice chip dot: green when usable, amber when degraded or recovering, red when off or unavailable.</summary>
    public AiAvailability VoiceLevel => _core.Voice switch
    {
        null or { Available: false } or { Mode: "Off" } => AiAvailability.Unavailable,
        { State: "Error" or "Recovering" } or { Stt: "Degraded" or "Unavailable" } or { Tts: "Degraded" } => AiAvailability.Degraded,
        _ => AiAvailability.Available,
    };

    /// <summary>The voice state in one word, for the top bar.</summary>
    public string VoiceStatusText => _core.Voice switch
    {
        null or { Available: false } => "Unavailable",
        { Mode: "Off" } => "Off",
        { State: "Muted" } => "Muted",
        { State: "Sleeping" } => "Sleeping",
        { State: "Listening" or "SpeechDetected" } => "Listening",
        { State: "Transcribing" } => "Transcribing",
        { State: "Thinking" } => "Thinking",
        { State: "AwaitingApproval" } => "Awaiting approval",
        { State: "Speaking" } => "Speaking",
        { State: "Error" } => "Problem",
        { State: "Recovering" } => "Reconnecting",
        _ => "Ready",
    };

    /// <summary>The Telegram link in one word, for the top bar.</summary>
    public string TelegramStatusText => _core.Telegram switch
    {
        TelegramStatus.Connected => "Connected",
        TelegramStatus.Connecting => "Connecting",
        TelegramStatus.Disconnected => "Disconnected",
        _ => "Not configured",
    };

    public AiAvailability RuntimeLevel => _core.IsOnline ? AiAvailability.Available : AiAvailability.Unavailable;

    public ObservableCollection<ContextLine> VoiceDetails { get; } = [];

    private void RebuildVoice()
    {
        VoiceDetails.Clear();
        if (_core.Voice is { Available: true } v)
        {
            VoiceDetails.Add(new("Mode", v.Mode));
            VoiceDetails.Add(new("Microphone", v.Mic + (string.IsNullOrEmpty(v.Microphone) ? string.Empty : " · " + v.Microphone)));
            VoiceDetails.Add(new("Speech recognition", v.Stt));
            VoiceDetails.Add(new("Speech output", v.Tts + (string.IsNullOrEmpty(v.SpeakerName) ? string.Empty : " · " + v.SpeakerName)));
            VoiceDetails.Add(new("Wake word", v.WakeWordEnabled ? v.WakePhrase + " · " + v.WakeWord : "off"));
        }

        Raise(nameof(VoiceChipText));
        Raise(nameof(VoiceStatusText));
        Raise(nameof(VoiceLevel));
        Raise(nameof(HasVoice));
        Raise(nameof(VoiceInStandby));
        Raise(nameof(CoreHint));
    }

    /// <summary>Whether personal memory is available in this session, in one word.</summary>
    public string MemoryStatusText => _core.MemoryEnabled ? "Ready" : "Not in this session";

    public bool HasVoice => _core.VoiceAvailable;

    // ------------------------------------------------------------------ OMI Core

    public OrbState CoreState => _core.Orb;

    /// <summary>The one short status near the core. It names what the runtime reports, never what it hopes to finish.</summary>
    public string CoreStatusText => _core.Orb switch
    {
        OrbState.Offline => "Offline",
        OrbState.Thinking => "Thinking",
        OrbState.Executing => "Executing",
        OrbState.WaitingApproval => "Waiting for approval",
        OrbState.Error => "Something went wrong",
        OrbState.Listening => "Listening",
        OrbState.Transcribing => "Transcribing",
        OrbState.Speaking => "Speaking",
        _ => "Ready",
    };

    public bool CoreIsWarning => _core.Orb == OrbState.WaitingApproval;

    /// <summary>The visual state of the Core. It is the runtime state, mapped once, for the whole shell to draw from.</summary>
    public CoreVisualState CoreVisualState => _previewState ?? CoreVisualStates.Map(_core.Orb);

    private CoreVisualState? _previewState;

    /// <summary>
    /// An optional override for the Core's appearance. It exists so that a debug build can show every state for a visual
    /// review; nothing in the shipped desktop ever sets it, so the Core can only ever show what the runtime reports.
    /// </summary>
    public CoreVisualState? PreviewState
    {
        get => _previewState;
        set
        {
            if (_previewState == value)
            {
                return;
            }

            _previewState = value;
            RaiseCoreState();
        }
    }

    private void RaiseCoreState()
    {
        Raise(nameof(CoreVisualState));
        Raise(nameof(CoreStateCaption));
        Raise(nameof(CoreStateLabel));
        Raise(nameof(CoreHint));
        Raise(nameof(CoreIsIdle));
        Raise(nameof(CoreIsListening));
        Raise(nameof(CoreIsThinking));
        Raise(nameof(CoreIsExecuting));
        Raise(nameof(CoreIsSpeaking));
        Raise(nameof(CoreIsApproval));
        Raise(nameof(CoreIsError));
        Raise(nameof(CoreIsOffline));
    }

    /// <summary>The one line under the Core: what the runtime is doing, in the shell's own words. Never a wish, never a plan.</summary>
    public string CoreStateCaption => CoreVisualState switch
    {
        CoreVisualState.Listening => "RUNTIME STATE: LISTENING // AUDIO CAPTURE",
        CoreVisualState.Thinking => "RUNTIME STATE: PROCESSING // NEURAL INFERENCE",
        CoreVisualState.Executing => "RUNTIME STATE: EXECUTING // CAPABILITY SEQUENCE",
        CoreVisualState.Speaking => "RUNTIME STATE: SYNTHESIZING // AUDIO EMISSION",
        CoreVisualState.WaitingApproval => "RUNTIME STATE: PENDING // USER APPROVAL REQUIRED",
        CoreVisualState.Error => "RUNTIME STATE: ALERT // ANOMALY DETECTED",
        CoreVisualState.Offline => "RUNTIME STATE: OFFLINE // RUNTIME HOST UNREACHABLE",
        _ => "RUNTIME STATE: READY // LISTENING STANDBY",
    };

    /// <summary>The short name of the current core state, used by the command bar and the state strip.</summary>
    public string CoreStateLabel => CoreVisualState switch
    {
        CoreVisualState.Listening => "LISTEN",
        CoreVisualState.Thinking => "THINK",
        CoreVisualState.Executing => "EXEC",
        CoreVisualState.Speaking => "SPEAK",
        CoreVisualState.WaitingApproval => "APPROVAL",
        CoreVisualState.Error => "ERROR",
        CoreVisualState.Offline => "OFFLINE",
        _ => "IDLE",
    };

    // The state strip is a set of indicators. Each one asks the runtime's state whether it is the current one; nothing can be clicked
    // to spoof a state.
    public bool CoreIsIdle => CoreVisualState == CoreVisualState.Idle;

    public bool CoreIsListening => CoreVisualState == CoreVisualState.Listening;

    public bool CoreIsThinking => CoreVisualState == CoreVisualState.Thinking;

    public bool CoreIsExecuting => CoreVisualState == CoreVisualState.Executing;

    public bool CoreIsSpeaking => CoreVisualState == CoreVisualState.Speaking;

    public bool CoreIsApproval => CoreVisualState == CoreVisualState.WaitingApproval;

    public bool CoreIsError => CoreVisualState == CoreVisualState.Error;

    public bool CoreIsOffline => CoreVisualState == CoreVisualState.Offline;

    /// <summary>
    /// What is true of the voice right now, in words, as the runtime reports it. Voice off, standby (only the wake phrase is heard),
    /// listening, transcribing and speaking are separate states; every line that offers an action names one that is really wired.
    /// </summary>
    public string CoreHint
    {
        get
        {
            if (!_core.IsOnline)
            {
                return "Runtime offline";
            }

            if (!_core.VoiceAvailable)
            {
                return "Voice is not available";
            }

            if (_core.VoiceMuted)
            {
                return "Voice is muted (unmute it in System)";
            }

            if (!_core.VoiceEnabled)
            {
                return "Voice off — click Core to enable";
            }

            switch (_core.Voice?.State)
            {
                case "Speaking":
                    return "Speaking — talk to interrupt";
                case "Listening" or "SpeechDetected" or "Interrupted":
                    return "Listening…";
                case "Transcribing":
                    return "Transcribing…";
                case "AwaitingApproval":
                    return "Waiting for your approval";
            }

            if (_core.VoiceTalking)
            {
                return "Listening… click Core to send";
            }

            if (CoreVisualState is CoreVisualState.Thinking or CoreVisualState.Executing || _core.Voice?.State == "Thinking")
            {
                return "Processing…";
            }

            if (CoreVisualState == CoreVisualState.WaitingApproval)
            {
                return "Waiting for your approval";
            }

            return _core.Voice is { WakeWordEnabled: true } voice && voice.WakeWord != "Unavailable"
                ? "Standby — say '" + WakeName(voice.WakePhrase) + "'"
                : "Standby — wake word unavailable, click Core";
        }
    }

    // The default wake phrase is "Omi" with the alias "Hey Omi"; the hint teaches the natural one. A custom phrase is shown as it is.
    private static string WakeName(string phrase) => phrase.Contains("omi", StringComparison.OrdinalIgnoreCase) ? "Hey Omi" : phrase;

    /// <summary>
    /// Voice is on and idle: only the wake phrase is listened for, nothing else is transcribed or sent. It is not "off" (the
    /// microphone is open for the wake phrase) and not "listening" (a conversation is open).
    /// </summary>
    public bool VoiceInStandby => _core.Voice is { Available: true, Mode: not ("Off" or "Mute"), State: "WakeListening" or "Sleeping" };

    /// <summary>
    /// The small Standby control: from voice off it turns voice on into standby, from standby it turns voice fully off (privacy), and
    /// from anywhere else it puts a conversation back to standby. Each is one of the existing voice commands.
    /// </summary>
    public void ToggleStandby()
    {
        if (!_core.VoiceAvailable)
        {
            return;
        }

        if (!_core.VoiceEnabled || _core.VoiceMuted)
        {
            _core.VoiceCommand("enable");
        }
        else if (VoiceInStandby)
        {
            _core.VoiceCommand("disable");
        }
        else
        {
            _core.VoiceCommand("sleep");
        }
    }

    public RelayCommand ToggleStandbyCommand { get; }

    /// <summary>
    /// The Core was clicked: stop speech while speaking, otherwise start or end push-to-talk, or turn voice on when it is off. It sends
    /// the same voice controls the voice buttons send and does nothing when no voice runtime is reported.
    /// </summary>
    public void CoreActivate()
    {
        if (!_core.VoiceAvailable)
        {
            return;
        }

        if (_core.VoiceSpeaking)
        {
            _core.VoiceCommand("stop-speaking");
        }
        else if (!_core.VoiceEnabled)
        {
            _core.VoiceCommand("enable");
        }
        else if (_core.VoiceTalking)
        {
            _core.VoiceCommand("ptt-stop");
        }
        else if (!_core.VoiceMuted)
        {
            _core.VoiceCommand("ptt-start");
        }
    }

    // ------------------------------------------------------------------ approvals (one prominent place; the cards decide through the shared authority)

    public ObservableCollection<ApprovalCardViewModel> PendingApprovals { get; } = [];

    public bool HasPendingApprovals => PendingApprovals.Count > 0;

    // ------------------------------------------------------------------ telemetry

    public ObservableCollection<MeterViewModel> Meters { get; } = [];

    public bool HasMeters => Meters.Count > 0;

    /// <summary>The load meters that carry a percentage (CPU, memory, storage). They are drawn as full-width bars.</summary>
    public ObservableCollection<MeterViewModel> LoadMeters { get; } = [];

    /// <summary>The environment readings (battery, Wi-Fi, volume, brightness). They are drawn as small cards; only real readings appear.</summary>
    public ObservableCollection<MeterViewModel> EnvironmentMeters { get; } = [];

    private void SampleStatus()
    {
        var s = _core.Status.Snapshot;
        Push(_cpu, s.CpuPercent);
        Push(_ram, s.RamPercent);
        var meters = new List<MeterViewModel>();
        if (s.CpuPercent is { } cpu)
        {
            meters.Add(new("cpu", "CPU", cpu, s.CpuText ?? string.Empty, [.. _cpu]));
        }

        if (s.RamPercent is { } ram)
        {
            meters.Add(new("ram", "Memory", ram, s.RamLabel ?? string.Empty, [.. _ram]));
        }

        if (s.StoragePercent is { } disk)
        {
            meters.Add(new("storage", "Storage", disk, s.StorageText ?? string.Empty, []));
        }

        if (s.BatteryPercent is { } battery)
        {
            meters.Add(new("battery", "Battery", battery, s.BatteryText ?? string.Empty, []));
        }

        if (s.WifiText is { Length: > 0 } wifi)
        {
            meters.Add(new("wifi", "Wi-Fi", null, wifi, []));
        }

        if (s.VolumePercent is { } volume)
        {
            meters.Add(new("volume", "Volume", s.Muted == true ? 0 : volume, s.VolumeText ?? string.Empty, []));
        }

        if (s.BrightnessPercent is { } brightness)
        {
            meters.Add(new("brightness", "Brightness", brightness, s.BrightnessText ?? string.Empty, []));
        }

        Meters.Clear();
        foreach (var meter in meters)
        {
            Meters.Add(meter);
        }

        LoadMeters.Clear();
        foreach (var meter in meters.Where(m => m.IsLoad))
        {
            LoadMeters.Add(meter);
        }

        EnvironmentMeters.Clear();
        foreach (var meter in meters.Where(m => !m.IsLoad))
        {
            EnvironmentMeters.Add(meter);
        }

        Raise(nameof(HasMeters));
    }

    private static void Push(List<double> samples, double? value)
    {
        if (value is not { } v)
        {
            return;
        }

        samples.Add(v);
        if (samples.Count > MaxSamples)
        {
            samples.RemoveAt(0);
        }
    }

    // ------------------------------------------------------------------ files

    /// <summary>The most recent file results from the conversation (newest first); the module reuses the file cards.</summary>
    public ObservableCollection<FileResultItem> RecentFiles { get; } = [];

    private void RebuildFiles()
    {
        var latest = _core.Conversation.Reverse().SelectMany(c => c.Files).Take(24).ToList();
        if (RecentFiles.SequenceEqual(latest))
        {
            return;
        }

        RecentFiles.Clear();
        foreach (var file in latest)
        {
            RecentFiles.Add(file);
        }
    }

    // ------------------------------------------------------------------ personal context

    public ObservableCollection<ContextLine> Context { get; } = [];

    public bool HasContext => Context.Count > 0;

    public int OpenLoopCount => _core.Agent.Loops.Count;

    /// <summary>What the personal agent says the owner is focused on. Empty when the personal agent says nothing.</summary>
    public string PersonalFocus { get; private set; } = string.Empty;

    /// <summary>The next thing the personal agent scheduled. Empty when there is none.</summary>
    public string PersonalNext { get; private set; } = string.Empty;

    /// <summary>The goal the personal agent is working towards. Empty when there is none.</summary>
    public string PersonalGoal { get; private set; } = string.Empty;

    /// <summary>The open loops, as a count. Zero when there are none.</summary>
    public string PersonalLoops { get; private set; } = string.Empty;

    private void RebuildContext()
    {
        var agent = _core.Agent;
        var lines = new List<ContextLine>();
        var focus = string.Empty;
        var next = string.Empty;
        var goal = string.Empty;
        var loops = string.Empty;
        if (_core.AgentEnabled)
        {
            if (agent.Focus is { Length: > 0 } agentFocus && agentFocus != "No current focus")
            {
                focus = agentFocus;
                lines.Add(new("Focus", focus));
            }

            if (agent.Upcoming.FirstOrDefault() is { } upcoming)
            {
                next = upcoming.Title + (upcoming.Detail.Length > 0 ? " · " + upcoming.Detail : string.Empty);
                lines.Add(new("Next", next));
            }

            if (agent.Goals.FirstOrDefault() is { } agentGoal)
            {
                goal = agentGoal.Title + (agentGoal.Detail.Length > 0 ? " · " + agentGoal.Detail : string.Empty);
                lines.Add(new("Goal", goal));
            }

            if (agent.Loops.Count > 0)
            {
                loops = agent.Loops.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                lines.Add(new("Open loops", loops));
            }
        }

        if (IdentitySummary is { Length: > 0 } identity)
        {
            lines.Add(new("You", identity));
        }

        Context.Clear();
        foreach (var line in lines)
        {
            Context.Add(line);
        }

        PersonalFocus = focus;
        PersonalNext = next;
        PersonalGoal = goal;
        PersonalLoops = loops;
        Raise(nameof(PersonalFocus));
        Raise(nameof(PersonalNext));
        Raise(nameof(PersonalGoal));
        Raise(nameof(PersonalLoops));
        Raise(nameof(HasContext));
        Raise(nameof(OpenLoopCount));
    }

    /// <summary>A small identity summary from what the owner has taught OMI (the first few remembered facts); empty if nothing yet.</summary>
    public string IdentitySummary => string.Join(" · ", _core.MemoryGroups.SelectMany(g => g.Items).Take(3).Select(i => i.Value));

    // ------------------------------------------------------------------ memory (search, list, inspect; forgetting stays the existing per-item action)

    public ObservableCollection<MemoryGroupViewModel> FilteredMemory { get; } = [];

    public string MemoryQuery
    {
        get => _memoryQuery;
        set
        {
            if (Set(ref _memoryQuery, value ?? string.Empty))
            {
                RebuildMemory();
            }
        }
    }

    public bool HasMemory => FilteredMemory.Count > 0;

    private void RebuildMemory()
    {
        var query = _memoryQuery.Trim();
        var groups = query.Length == 0
            ? _core.MemoryGroups.ToList()
            : _core.MemoryGroups
                .Select(g => new MemoryGroupViewModel(
                    g.Title,
                    [.. g.Items.Where(i => i.Label.Contains(query, StringComparison.OrdinalIgnoreCase) || i.Value.Contains(query, StringComparison.OrdinalIgnoreCase))]))
                .Where(g => g.Items.Count > 0)
                .ToList();
        FilteredMemory.Clear();
        foreach (var group in groups)
        {
            FilteredMemory.Add(group);
        }

        Raise(nameof(HasMemory));
        RebuildContext();
    }

    // ------------------------------------------------------------------ plumbing

    private void OnCoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellCore.Orb):
                Raise(nameof(CoreState));
                Raise(nameof(CoreStatusText));
                Raise(nameof(CoreIsWarning));
                Raise(nameof(CoreHint));
                RaiseCoreState();
                break;
            case nameof(ShellCore.Ai):
            case nameof(ShellCore.ProviderNote):
                Raise(nameof(AiDetail));
                Raise(nameof(ProviderNote));
                Raise(nameof(HasProviderNote));
                Raise(nameof(ProviderStatusText));
                break;
            case nameof(ShellCore.IsOnline):
                Raise(nameof(RuntimeText));
                Raise(nameof(RuntimeOnline));
                Raise(nameof(RuntimeLevel));
                Raise(nameof(RuntimeStatusText));
                break;
            case nameof(ShellCore.Telegram):
                Raise(nameof(TelegramStatusText));
                break;
            case nameof(ShellCore.Voice):
                Raise(nameof(CoreHint));
                RebuildVoice();
                break;
        }
    }

    private void OnConversationChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
        {
            foreach (var command in e.NewItems.OfType<CommandViewModel>())
            {
                Hook(command);
            }

            // A new command (typed, spoken or from Telegram) never opens the history by itself: Home stays Core-centred and the
            // newest command is summarised in one line next to the composer. The owner opens the history deliberately.
            RaiseLatest();
        }

        RebuildApprovals();
        RebuildFiles();
    }

    /// <summary>The newest command (typed, spoken or from Telegram), or null before any.</summary>
    public CommandViewModel? LatestCommand => _core.Conversation.LastOrDefault();

    public bool HasLatest => LatestCommand is not null;

    /// <summary>
    /// One bounded line about the newest command: its reply once there is one, otherwise what it is doing. It lets the owner see an
    /// answer without the history opening; Telegram-origin commands are marked so their origin is clear.
    /// </summary>
    public string LatestSummary
    {
        get
        {
            if (LatestCommand is not { } command)
            {
                return string.Empty;
            }

            var text = string.IsNullOrWhiteSpace(command.Reply) ? command.StatusLine : command.Reply;
            text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length > LatestSummaryLength)
            {
                text = text[..LatestSummaryLength] + "…";
            }

            return command.FromTelegram ? "Telegram · " + text : text;
        }
    }

    public bool LatestRtl => LatestCommand is { } command && TextDirection.IsRightToLeft(string.IsNullOrWhiteSpace(command.Reply) ? command.OwnerText : command.Reply);

    private const int LatestSummaryLength = 180;

    private void RaiseLatest()
    {
        Raise(nameof(LatestCommand));
        Raise(nameof(HasLatest));
        Raise(nameof(LatestSummary));
        Raise(nameof(LatestRtl));
    }

    private void Hook(CommandViewModel command)
    {
        if (!_hooked.Add(command))
        {
            return;
        }

        command.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CommandViewModel.Reply) or nameof(CommandViewModel.StatusLine) && ReferenceEquals(command, LatestCommand))
            {
                Raise(nameof(LatestSummary));
                Raise(nameof(LatestRtl));
            }
        };

        command.Approvals.CollectionChanged += (_, _) => RebuildApprovals();
        command.Files.CollectionChanged += (_, _) => RebuildFiles();
        foreach (var card in command.Approvals)
        {
            HookCard(card);
        }
    }

    private void HookCard(ApprovalCardViewModel card)
    {
        if (_hookedCards.Add(card))
        {
            card.PropertyChanged += (_, _) => RebuildApprovals();
        }
    }

    private void RebuildApprovals()
    {
        var pending = new List<ApprovalCardViewModel>();
        foreach (var command in _core.Conversation)
        {
            foreach (var card in command.Approvals)
            {
                HookCard(card);
                if (card.IsPending)
                {
                    pending.Add(card);
                }
            }
        }

        if (!PendingApprovals.SequenceEqual(pending))
        {
            PendingApprovals.Clear();
            foreach (var card in pending)
            {
                PendingApprovals.Add(card);
            }
        }

        Raise(nameof(HasPendingApprovals));
        Raise(nameof(PendingApprovalCount));
        Raise(nameof(PendingApprovalsText));
        Raise(nameof(ApprovalCountText));
    }

    public void Dispose()
    {
        _core.PropertyChanged -= OnCoreChanged;
        _core.Conversation.CollectionChanged -= OnConversationChanged;
    }
}
