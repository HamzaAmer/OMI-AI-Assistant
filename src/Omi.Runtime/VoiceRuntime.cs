using Omi.Infrastructure.Voice;
using Omi.Ipc;
using Omi.Shell;
using Omi.Voice;

namespace Omi.Runtime;

/// <summary>
/// The seam between the voice runtime and the rest of this runtime: a spoken turn goes to the Brain through the runtime IPC service
/// (the same scheduler and approvals as everything else), and approvals come from the shared approval authority. It is created before
/// the IPC service exists and bound to it afterwards.
/// </summary>
public sealed class VoiceBridge : IVoiceBrainPort, IVoiceApprovals
{
    private readonly IApprovalAuthority _authority;
    private readonly object _gate = new();
    private readonly List<VoiceApproval> _pending = [];
    private RuntimeIpcService? _service;

    public VoiceBridge(IApprovalAuthority authority)
    {
        _authority = authority;
        authority.Raised += OnRaised;
        authority.Resolved += OnResolved;
    }

    public event Action<VoiceApproval>? Raised;

    public event Action<string>? Resolved;

    public void Bind(RuntimeIpcService service) => _service = service;

    private SpeechLexicon _lexicon = new();

    /// <summary>Set by the voice runtime when the owner turned transcript diagnostics on; transcripts are then logged.</summary>
    public Action<string>? Log { get; set; }

    public bool LogTranscripts { get; set; }

    /// <summary>The owner's deterministic speech lexicon (defaults until a data directory is given).</summary>
    public SpeechLexicon Lexicon => _lexicon;

    /// <summary>Uses one lexicon instance for the microphone and for Telegram voice notes.</summary>
    public void UseLexicon(SpeechLexicon lexicon) => _lexicon = lexicon;

    /// <summary>Keeps the owner's speech lexicon file in the runtime data directory.</summary>
    public void UseDataDirectory(string directory) => _lexicon = new SpeechLexicon(Path.Combine(directory, "voice-lexicon.json"));

    /// <summary>
    /// One spoken turn. The transcript is only cleaned by the deterministic lexicon and then goes through the SAME Brain entry as
    /// typed text (local-first router, tools, policy, approvals, provider resilience): this bridge decides nothing and routes nothing.
    /// </summary>
    public async Task<VoiceTurnResult> RunTurnAsync(string text, CancellationToken cancellationToken)
    {
        if (_service is null)
        {
            return new VoiceTurnResult(string.Empty, true, "error");
        }

        var send = _lexicon.Apply(text);
        if (LogTranscripts && Log is { } log)
        {
            log($"voice: transcript [{new string(send.Where(c => !char.IsControl(c)).ToArray())}]");
        }

        var reply = await _service.RunVoiceTurnAsync(send, cancellationToken);
        return new VoiceTurnResult(reply.Text, reply.Failed || reply.Halted, reply.Route ?? string.Empty);
    }

    public IReadOnlyList<VoiceApproval> Pending()
    {
        lock (_gate)
        {
            return [.. _pending];
        }
    }

    public bool Decide(string id, bool approve) => _authority.Decide(id, approve);

    private void OnRaised(ApprovalRaised raised)
    {
        var fromVoice = !string.IsNullOrEmpty(raised.CommandId) && _service?.IsVoiceCommand(raised.CommandId) == true;
        var approval = new VoiceApproval(raised.Id, raised.Summary, fromVoice);
        lock (_gate)
        {
            _pending.RemoveAll(a => a.Id == raised.Id);
            _pending.Add(approval);
        }

        Raised?.Invoke(approval);
    }

    private void OnResolved(string id, ApprovalCardState state)
    {
        lock (_gate)
        {
            _pending.RemoveAll(a => a.Id == id);
        }

        Resolved?.Invoke(id);
    }
}

/// <summary>
/// Voice as a transport of the always-on runtime. It owns the voice controller, keeps the owner's non-secret voice settings, passes a
/// client's controls to the controller and publishes the voice state to every client. The Desktop is only its display and remote.
/// </summary>
public sealed class VoiceRuntime : IVoiceHost, IDisposable
{
    private readonly VoiceController _controller;
    private readonly string _dataDirectory;
    private readonly Action<string> _log;
    private readonly IDisposable? _resources;
    private VoiceSettings _settings;
    private RuntimeIpcService? _service;

    public VoiceRuntime(VoiceController controller, VoiceSettings settings, string dataDirectory, Action<string> log, IDisposable? resources = null)
    {
        _controller = controller;
        _settings = settings;
        _dataDirectory = dataDirectory;
        _log = log;
        _resources = resources;
    }

    public VoiceController Controller => _controller;

    internal VoiceBridge? Bridge { get; init; }

    public VoiceSettings Settings => _settings;

    /// <summary>Builds the production voice path: local mic, speaker, VAD and wake word; cloud speech providers only if their own keys exist.</summary>
    public static VoiceRuntime Create(Func<string, string?> env, string dataDirectory, HttpClient http, VoiceBridge bridge, Action<string> log)
    {
        var settings = VoiceSettingsStore.Load(dataDirectory);
        // Read again on every use: a key set while the runtime is running (or after it started) is found without a restart.
        VoiceProviderSettings Load() => VoiceProviderSettings.Load(env);
        var stt = new ConfiguredSttProvider(Load, http);
        var tts = new ConfiguredTtsProvider(Load, http);
        var wake = new SystemSpeechWakeWordProvider();
        var input = new WaveInAudioInput();
        var output = new WaveOutAudioOutput();
        output.Select(settings.Speaker);
        var parts = new VoiceControllerParts(input, output, new EnergyVad(), wake, stt, tts, bridge, bridge);
        var controller = new VoiceController(parts, settings, log: log);
        log($"voice: ready (mode {settings.Mode}, wake {wake.Health}; stt {stt.Describe()}; tts {tts.Describe()})");
        bridge.Log = log;
        bridge.LogTranscripts = settings.LogTranscripts;
        bridge.UseDataDirectory(dataDirectory);
        return new VoiceRuntime(controller, settings, dataDirectory, log, new CompositeDisposable(input, output, wake)) { Bridge = bridge };
    }

    /// <summary>Starts the controller and publishes its state to the IPC service (and to any client that connects later).</summary>
    public void Attach(RuntimeIpcService service, VoiceBridge? bridge = null)
    {
        _service = service;
        bridge?.Bind(service);
        service.AttachVoice(this);
        var lastMode = _controller.Snapshot.Mode;
        _controller.Changed += snapshot =>
        {
            service.PublishVoice(ToDto(snapshot));

            // Shutting the runtime down turns the controller off; that is not the owner choosing "off", so it is never saved.
            if (!_stopping && snapshot.Mode != lastMode)
            {
                lastMode = snapshot.Mode;
                _settings = _settings with { Mode = snapshot.Mode };
                VoiceSettingsStore.Save(_dataDirectory, _settings);
            }
        };
        _controller.Start();
        service.PublishVoice(ToDto(_controller.Snapshot));
    }

    public void Command(string action, string? value)
    {
        switch (action)
        {
            case "enable" or "wake":
                _controller.SetMode(VoiceMode.Enabled);
                break;
            case "disable":
                _controller.SetMode(VoiceMode.Off);
                break;
            case "sleep":
                _controller.SetMode(VoiceMode.Sleep);
                break;
            case "mute":
                _controller.SetMode(VoiceMode.Mute);
                break;
            case "unmute":
                _controller.SetMode(VoiceMode.Enabled);
                break;
            case "ptt-start":
                _controller.PushToTalk(true);
                break;
            case "ptt-stop":
                _controller.PushToTalk(false);
                break;
            case "stop-speaking":
                _controller.StopSpeaking();
                break;
            case "set" when value is not null:
                ApplySetting(value);
                break;
        }
    }

    private void ApplySetting(string pair)
    {
        var split = pair.IndexOf('=');
        if (split <= 0)
        {
            return;
        }

        var key = pair[..split].Trim().ToLowerInvariant();
        var value = pair[(split + 1)..].Trim();
        var next = key switch
        {
            "microphone" => _settings with { Microphone = value.Length == 0 ? null : value },
            "speaker" => _settings with { Speaker = value.Length == 0 ? null : value },
            "wakephrase" when value.Length is > 0 and <= 40 => _settings with { WakePhrase = value },
            "language" when value is "ar" or "en" or "auto" => _settings with { Language = value },
            "sensitivity" when double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) =>
                _settings with { VadSensitivity = Math.Clamp(s, 0, 1) },
            "wakeword" => _settings with { WakeWordEnabled = value is "on" or "true" or "1" },
            // Other phrases that wake OMI, separated by "|" (the wake phrase itself always wakes it). WakePhrases bounds and cleans them.
            "wakealiases" => _settings with { WakeAliases = WakePhrases.All(_settings.WakePhrase, value.Split('|')).Skip(1).ToArray() },
            "ack" => _settings with { SpeakAcknowledgement = value is "on" or "true" or "1" },
            "transcript" => _settings with { ShowTranscript = value is "on" or "true" or "1" },
            "logtranscripts" => _settings with { LogTranscripts = value is "on" or "true" or "1" },
            "rate" when double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) =>
                _settings with { SpeechRate = Math.Clamp(r, 0.5, 2.0) },
            "volume" when double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) =>
                _settings with { Volume = Math.Clamp(v, 0, 2.0) },
            _ => _settings,
        };
        if (next == _settings)
        {
            return;
        }

        _settings = next with { Mode = _controller.Snapshot.Mode };
        VoiceSettingsStore.Save(_dataDirectory, _settings);
        _controller.Apply(_settings);
        if (Bridge is not null)
        {
            Bridge.LogTranscripts = _settings.LogTranscripts;
        }
    }

    public VoiceDto ToDto(VoiceSnapshot s) => new(
        true,
        s.State.ToString(),
        s.Mode.ToString(),
        s.Health.Overall.ToString(),
        s.Health.WakeWord.ToString(),
        s.Health.Vad.ToString(),
        s.Health.Stt.ToString(),
        s.Health.Tts.ToString(),
        s.Health.Mic.ToString(),
        s.Health.Speaker.ToString(),
        s.WakePhrase,
        s.Heard,
        s.Said,
        s.Notice,
        s.MicActive,
        s.PushToTalk,
        s.Microphone,
        s.Speaker,
        _settings.Language,
        _settings.WakeWordEnabled,
        s.Metrics.WakeMs,
        s.Metrics.SttMs,
        s.Metrics.BrainMs,
        s.Metrics.TtsFirstAudioMs,
        s.Metrics.TurnMs,
        s.Metrics.BargeInMs,
        s.Metrics.Turns,
        s.Metrics.Interruptions,
        _controller.Microphones(),
        _controller.Speakers());

    private volatile bool _stopping;

    public async Task StopAsync()
    {
        _stopping = true;
        try
        {
            await _controller.StopAsync();
        }
        catch (Exception failure)
        {
            _log("voice: stop failed " + failure.GetType().Name);
        }
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _resources?.Dispose();
    }

    private sealed class CompositeDisposable(params IDisposable[] items) : IDisposable
    {
        public void Dispose()
        {
            foreach (var item in items)
            {
                try
                {
                    item.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }
    }
}