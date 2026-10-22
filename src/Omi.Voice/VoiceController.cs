using System.Diagnostics;
using System.Threading.Channels;

namespace Omi.Voice;

/// <summary>The providers and devices one voice controller works with. Any provider but the VAD, the Brain and the audio devices may be absent.</summary>
public sealed record VoiceControllerParts(
    IAudioInput Input,
    IAudioOutput Output,
    IVadProvider Vad,
    IWakeWordProvider? Wake,
    ISttProvider? Stt,
    ITtsProvider? Tts,
    IVoiceBrainPort Brain,
    IVoiceApprovals? Approvals = null);

/// <summary>
/// The voice runtime: microphone frames in, a conversation out. Everything that changes state runs on one logical loop, so the
/// sequence of states is deterministic and testable; audio, speech recognition, the Brain and synthesis run beside it and report
/// back by posting work to that loop. It owns no provider SDK and no Brain: those are the ports it is given.
/// Barge-in interrupts the speech, never the command: the Brain turn keeps running, and a reply that is no longer current is not spoken.
/// </summary>
public sealed partial class VoiceController : IDisposable
{
    private const double EchoCoupling = 1.0;

    /// <summary>Barge-in needs the microphone to be this much louder than the echo of OMI own voice measured at the microphone.</summary>
    private const double EchoMargin = 1.8;

    private readonly VoiceControllerParts _parts;
    private readonly VoiceLimits _limits;
    private readonly TimeProvider _time;
    private readonly Action<string> _log;
    private readonly VoiceStateMachine _machine = new();
    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<SpeechItem> _speech = Channel.CreateUnbounded<SpeechItem>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly List<VoiceApproval> _voiceApprovals = [];
    private VoiceSettings _settings;
    private VoiceMetrics _metrics = new();
    private VoiceSnapshot _snapshot = VoiceSnapshot.Off;
    private CancellationTokenSource _speechCts = new();
    private Task _loop = Task.CompletedTask;
    private Task _speaker = Task.CompletedTask;
    private long _frame;
    private long _listenDeadline;
    private long _cooldownUntil;
    private long _wakeRefractoryUntil;
    private long _approvalDeadline = long.MaxValue;
    private int _queuedFrames;
    private int _pendingSpeech;
    private int _bargeRun;
    private int _speakFrames;
    private int _graceFrames;
    private double _echoPeak;
    private double _lastLevel;
    private int _speechGeneration;
    private int _turnCounter;
    private int _latestTurn;
    private bool _ptt;
    private List<byte[]> _pttBuffer = [];
    private string? _heard;
    private string? _said;
    private string? _notice;
    private bool _sttFailed;
    private bool _ttsFailed;
    private bool _wakeNoticeGiven;
    private long _speechEndTicks;
    private long _bargeStartTicks;
    private bool _started;
    private bool _recovering;

    public VoiceController(VoiceControllerParts parts, VoiceSettings settings, VoiceLimits? limits = null, TimeProvider? time = null, Action<string>? log = null)
    {
        _parts = parts;
        _settings = settings;
        _limits = limits ?? new VoiceLimits();
        _time = time ?? TimeProvider.System;
        _log = log ?? (_ => { });
        parts.Vad.Configure(settings.VadSensitivity);
        ConfigureWake(settings);
    }

    private void ConfigureWake(VoiceSettings settings)
    {
        _parts.Wake?.Configure(settings.WakePhrase);
        _parts.Wake?.ConfigureAliases(settings.WakeAliases);
    }

    /// <summary>The wake phrase first, then the owner's aliases: every phrase that wakes OMI from standby.</summary>
    private IReadOnlyList<string> WakePhraseList() => WakePhrases.All(_parts.Wake?.Phrase ?? _settings.WakePhrase, _settings.WakeAliases);

    /// <summary>Raised on every change of state, health, metrics or what was heard and said. Never carries audio.</summary>
    public event Action<VoiceSnapshot>? Changed;

    public VoiceSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public VoiceState State => _machine.State;

    private long _processed;

    /// <summary>How many events the voice loop has handled. A loop that spins would grow this with no input; an idle one does not.</summary>
    public long Processed => Interlocked.Read(ref _processed);

    /// <summary>The capture devices that exist now (names only), for a settings list.</summary>
    public IReadOnlyList<string> Microphones() => _parts.Input.Devices();

    public IReadOnlyList<string> Speakers() => _parts.Output.Devices();

    // ------------------------------------------------------------------ lifecycle

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _parts.Input.Frame += OnCapturedFrame;
        _parts.Input.Lost += OnInputLost;
        _parts.Output.Lost += OnOutputLost;
        if (_parts.Approvals is { } approvals)
        {
            approvals.Raised += a => Post(() => OnApprovalRaised(a));
            approvals.Resolved += id => Post(() => OnApprovalResolved(id));
        }

        _loop = Task.Run(RunLoopAsync);
        _speaker = Task.Run(RunSpeakerAsync);
        Post(() => ApplyMode(_settings.Mode));
    }

    public async Task StopAsync()
    {
        if (!_started)
        {
            return;
        }

        _started = false;
        Post(() => ApplyMode(VoiceMode.Off));
        await Task.Delay(30);
        _work.Writer.TryComplete();
        _speech.Writer.TryComplete();
        await _stop.CancelAsync();
        try
        {
            await Task.WhenAll(_loop, _speaker).WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
        {
        }

        _parts.Input.Frame -= OnCapturedFrame;
        _parts.Input.Lost -= OnInputLost;
        _parts.Output.Lost -= OnOutputLost;
        _parts.Input.Stop();
        _parts.Output.Stop();
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    // ------------------------------------------------------------------ what the owner and the host can ask

    public void Apply(VoiceSettings settings) => Post(() =>
    {
        var previous = _settings;
        _settings = settings;
        _parts.Vad.Configure(settings.VadSensitivity);
        ConfigureWake(settings);
        if (settings.Speaker != previous.Speaker)
        {
            _parts.Output.Select(settings.Speaker);
        }

        if (settings.Mode != previous.Mode || settings.Microphone != previous.Microphone)
        {
            ApplyMode(settings.Mode, restartInput: settings.Microphone != previous.Microphone);
        }

        Publish();
    });

    public void SetMode(VoiceMode mode) => Post(() => SetModeInternal(mode));

    /// <summary>Push-to-talk: down starts listening directly (no wake word), up ends the utterance. Muted or disabled voice ignores it.</summary>
    public void PushToTalk(bool down) => Post(() =>
    {
        if (down)
        {
            BeginPushToTalk();
        }
        else
        {
            EndPushToTalk();
        }
    });

    /// <summary>Speaks a short text (a notification, an announcement). Ignored while sleeping, muted or disabled.</summary>
    public void Say(string text) => Post(() => EnqueueSpeech(text, countAsReply: false));

    /// <summary>Cuts whatever OMI is saying and clears what it was about to say. The commands themselves are untouched.</summary>
    public void StopSpeaking() => Post(() =>
    {
        CutSpeech();
        if (_machine.State == VoiceState.Speaking)
        {
            Transition(VoiceTrigger.StopSpeaking);
            BeginListening();
        }
    });

    // ------------------------------------------------------------------ the loop

    private void Post(Action action) => _work.Writer.TryWrite(action);

    private async Task RunLoopAsync()
    {
        try
        {
            await foreach (var action in _work.Reader.ReadAllAsync(_stop.Token))
            {
                Interlocked.Increment(ref _processed);
                try
                {
                    action();
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    // One bad event never stops the voice runtime; it is noted and the state stays honest.
                    _log("voice: internal error " + failure.GetType().Name);
                    _notice = "Voice hit an internal error and recovered.";
                    Publish();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnCapturedFrame(byte[] frame)
    {
        if (Interlocked.Increment(ref _queuedFrames) > _limits.MaxQueuedFrames)
        {
            // The loop is behind: this frame is dropped, memory never grows.
            Interlocked.Decrement(ref _queuedFrames);
            return;
        }

        _work.Writer.TryWrite(() =>
        {
            Interlocked.Decrement(ref _queuedFrames);
            OnFrame(frame);
        });
    }

    private void OnFrame(byte[] frame)
    {
        _frame++;
        var state = _machine.State;
        if (state is VoiceState.Disabled or VoiceState.Muted or VoiceState.Error or VoiceState.Recovering)
        {
            return;
        }

        if (_ptt)
        {
            if (_pttBuffer.Count < _limits.MaxPushToTalkFrames)
            {
                _pttBuffer.Add(frame);
            }
            else
            {
                EndPushToTalk();
            }

            return;
        }

        if (_frame < _cooldownUntil)
        {
            // The tail of OMI own speech: ignored, and nothing of it is kept.
            return;
        }

        var gate = 0.0;
        if (state == VoiceState.Speaking)
        {
            // What the microphone hears of OMI own voice is measured while it speaks (the first moments cannot be the owner: they
            // are the start of playback). Only speech clearly louder than that echo, and sustained, can interrupt.
            var level = VoiceAudio.Rms(frame);
            _lastLevel = level;
            _speakFrames++;
            _echoPeak = _speakFrames <= _graceFrames
                ? Math.Max(_echoPeak * 0.99, level)
                : Math.Max(_echoPeak * 0.995, Math.Min(level, _echoPeak * 1.15));
            gate = Math.Max(_parts.Output.Level * EchoCoupling, _echoPeak * EchoMargin);
        }

        var result = _parts.Vad.Process(frame, gate);
        Array.Clear(frame);

        if (state == VoiceState.Listening && !result.InSpeech && _frame >= _listenDeadline)
        {
            Transition(VoiceTrigger.ListenTimeout);
            return;
        }

        if (state == VoiceState.AwaitingApproval && _frame >= _approvalDeadline && _voiceApprovals.Count > 0 && !result.InSpeech)
        {
            // Nobody answered: the approval stays open for Telegram and the Desktop, the voice simply stops waiting.
            _approvalDeadline = long.MaxValue;
            EnqueueSpeech(Arabic() ? "ما سمعت ردك. الطلب ينتظر في Telegram أو Desktop." : "I did not hear an answer. The request waits on Telegram or the Desktop.", false);
        }

        if (state == VoiceState.Speaking && result.InSpeech)
        {
            if (_speakFrames <= _graceFrames)
            {
                // The start of playback: anything heard now is its own echo.
                _bargeRun = 0;
                return;
            }

            _bargeRun++;
            if (_bargeRun == 1)
            {
                _bargeStartTicks = _time.GetTimestamp();
            }

            if (_bargeRun >= _limits.BargeInFrames)
            {
                _log($"voice: barge-in (owner speech {_bargeRun} frames, mic level {_lastLevel:F3} over gate {gate:F3}, echo peak {_echoPeak:F3}, {_speakFrames * VoiceAudio.FrameMilliseconds} ms into speech)");
                BargeIn();
            }

            return;
        }

        if (state == VoiceState.Speaking)
        {
            _bargeRun = 0;
        }

        switch (result.Event)
        {
            case VadEvent.SpeechStart:
                _log($"voice: vad speech-start (state {_machine.State}, level {result.Level:F3})");
                if (_machine.State is VoiceState.Listening or VoiceState.Thinking or VoiceState.AwaitingApproval)
                {
                    Transition(VoiceTrigger.SpeechStarted);
                }

                break;
            case VadEvent.SpeechEnd when result.Segment is { } segment:
                OnSegment(segment);
                break;
            case VadEvent.Discarded:
                if (_machine.State == VoiceState.SpeechDetected)
                {
                    Transition(VoiceTrigger.SpeechDiscarded);
                    BeginListening();
                }

                break;
        }
    }

    private void OnSegment(byte[] segment)
    {
        _speechEndTicks = _time.GetTimestamp();
        _log($"voice: vad speech-end ({segment.Length / VoiceAudio.FrameBytes} frames, state {_machine.State})");
        switch (_machine.State)
        {
            case VoiceState.WakeListening or VoiceState.Sleeping:
                DetectWake(segment);
                break;
            case VoiceState.SpeechDetected:
                if (Transition(VoiceTrigger.SpeechEnded))
                {
                    Transcribe(segment);
                }
                else
                {
                    Array.Clear(segment);
                }

                break;
            default:
                // A stale utterance (the state moved on): dropped and cleared.
                Array.Clear(segment);
                break;
        }
    }

    // ------------------------------------------------------------------ wake word

    private void DetectWake(byte[] segment)
    {
        var wake = _parts.Wake;
        if (wake is null || !_settings.WakeWordEnabled || wake.Health == ComponentHealth.Unavailable)
        {
            Array.Clear(segment);
            if (!_wakeNoticeGiven)
            {
                _wakeNoticeGiven = true;
                _notice = "Wake word is unavailable. Push-to-talk still works.";
                Publish();
            }

            return;
        }

        if (_frame < _wakeRefractoryUntil)
        {
            Array.Clear(segment);
            return;
        }

        var started = _time.GetTimestamp();
        _ = Task.Run(async () =>
        {
            WakeResult result;
            try
            {
                result = await wake.DetectAsync(segment, _stop.Token);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                result = new WakeResult(false, 0);
                _log("voice: wake provider failed " + failure.GetType().Name);
            }
            finally
            {
                Array.Clear(segment);
            }

            var elapsed = (long)_time.GetElapsedTime(started).TotalMilliseconds;
            if (result.Detected)
            {
                Post(() => OnWake(elapsed));
            }
        });
    }

    private void OnWake(long detectionMs)
    {
        if (_machine.State is not (VoiceState.WakeListening or VoiceState.Sleeping) || _frame < _wakeRefractoryUntil)
        {
            return;
        }

        _wakeRefractoryUntil = _frame + _limits.WakeRefractoryFrames;
        _metrics = _metrics with { WakeMs = detectionMs };
        _log($"voice: wake detected ({detectionMs} ms)");
        if (!_sttFailed)
        {
            _notice = null;
        }

        Transition(VoiceTrigger.WakeDetected);
        BeginListening();
        if (_settings.SpeakAcknowledgement)
        {
            EnqueueSpeech(Arabic() ? "نعم؟" : "Yes?", false);
        }
    }
    // ------------------------------------------------------------------ speech to text

    private void Transcribe(byte[] segment)
    {
        var stt = _parts.Stt;
        if (stt is null || stt.Health == ComponentHealth.Unavailable)
        {
            Array.Clear(segment);
            _sttFailed = true;
            _notice = VoiceFailureText.Owner(new VoiceProviderException(VoiceFailureKind.ConfigurationMissing, "Speech recognition is not configured."), Arabic(), "stt");
            Transition(VoiceTrigger.SttFailed);
            BeginListening();

            // Spoken only if speech output works on its own; it is skipped silently when it does not.
            EnqueueSpeech(Arabic() ? "الكلام للنص غير مضبوط." : "Speech recognition is not set up.", false);
            return;
        }

        var started = _time.GetTimestamp();
        var options = new SttOptions(_settings.Language);
        _log($"voice: stt started ({segment.Length / 32} ms of audio, {stt.Name})");
        _ = Task.Run(async () =>
        {
            SttResult? result = null;
            Exception? error = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                result = await stt.TranscribeAsync(segment, options, timeout.Token);
            }
            catch (Exception failure) when (!_stop.IsCancellationRequested)
            {
                error = failure;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                Array.Clear(segment);
            }

            var elapsed = (long)_time.GetElapsedTime(started).TotalMilliseconds;
            Post(() => OnTranscript(result, error, elapsed));
        });
    }

    private void OnTranscript(SttResult? result, Exception? error, long sttMs)
    {
        if (_machine.State != VoiceState.Transcribing)
        {
            return;
        }

        if (error is not null)
        {
            _sttFailed = true;
            // Only the failure category and status are logged (never a provider message, a key or a transcript), and the owner
            // sees the provider-neutral sentence.
            _log("voice: stt failed: " + VoiceFailureText.Log(error));
            _notice = VoiceFailureText.Owner(error, Arabic(), "stt");
            Transition(VoiceTrigger.SttFailed);
            BeginListening();
            if (!VoiceFailureText.IsAccountProblem(error))
            {
                // An account problem (key, permission, credit) would only fail again to speak: the notice on screen says it.
                EnqueueSpeech(Arabic() ? "ما قدرتش نفهمك، عاود." : "I could not understand that. Please try again.", false);
            }

            return;
        }

        _sttFailed = false;
        var text = (result?.Text ?? string.Empty).Trim();
        _log($"voice: stt succeeded in {sttMs} ms ({text.Length} characters)");
        _metrics = _metrics with { SttMs = sttMs, SpeechEndMs = _limits.SilenceFrames * VoiceAudio.FrameMilliseconds };
        if (text.Length == 0)
        {
            Transition(VoiceTrigger.TranscriptEmpty);
            BeginListening();
            Publish();
            return;
        }

        _heard = _settings.ShowTranscript ? Clip(text, 140) : null;
        HandleTranscript(text);
    }

    private void HandleTranscript(string text)
    {
        // A yes or a no answers the one open voice approval, and nothing else can.
        if (_voiceApprovals.Count > 0 && _parts.Approvals is { } approvals)
        {
            AnswerApproval(text, approvals);
            return;
        }

        // A wake phrase said at the start of an utterance that is already being listened to is activation, not part of the command.
        var spoken = WakePhrases.StripLeading(text, WakePhraseList());
        switch (VoiceGrammar.Match(spoken))
        {
            case VoiceCommand.Sleep:
                CutSpeech();
                _settings = _settings with { Mode = VoiceMode.Sleep };
                Transition(VoiceTrigger.Sleep);
                _parts.Vad.Reset();
                Publish();
                return;
            case VoiceCommand.StopSpeaking:
                CutSpeech();
                Transition(VoiceTrigger.StopSpeaking);
                BeginListening();
                return;
            case VoiceCommand.MuteMicrophone:
                SetModeInternal(VoiceMode.Mute);
                return;
        }

        var brainText = VoiceGrammar.ForBrain(spoken);
        if (_settings.LogTranscripts)
        {
            _log($"voice: transcript [{text}] -> command [{brainText}] codes {string.Join(" ", brainText.Select(c => ((int)c).ToString("X4")))}");
        }

        if (brainText.Length == 0)
        {
            // Only the wake name was heard.
            Transition(VoiceTrigger.TranscriptEmpty);
            BeginListening();
            return;
        }

        var turn = ++_turnCounter;
        _latestTurn = turn;
        _log("voice: command submitted");
        Transition(VoiceTrigger.TranscriptReady);
        Publish();
        var started = _time.GetTimestamp();
        var speechEnd = _speechEndTicks;
        _ = Task.Run(async () =>
        {
            VoiceTurnResult? reply;
            try
            {
                reply = await _parts.Brain.RunTurnAsync(brainText, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception failure)
            {
                _log("voice: brain turn failed " + failure.GetType().Name);
                reply = new VoiceTurnResult(string.Empty, true, "error");
            }

            var brainMs = (long)_time.GetElapsedTime(started).TotalMilliseconds;
            var turnMs = (long)_time.GetElapsedTime(speechEnd).TotalMilliseconds;
            Post(() => OnReply(turn, reply, brainMs, turnMs));
        });
    }

    private void AnswerApproval(string text, IVoiceApprovals approvals)
    {
        var open = _voiceApprovals.Count == 1 ? _voiceApprovals[0] : null;
        var answer = VoiceApprovalRules.Interpret(text);
        if (open is not null && answer != VoiceAnswer.None)
        {
            var kind = VoiceApprovalRules.Classify(open.Summary);
            // A denial is always accepted; an approval only for what is allowed to be approved by voice.
            if (answer == VoiceAnswer.No || kind == VoiceApprovalClass.Voice)
            {
                var decided = approvals.Decide(open.Id, answer == VoiceAnswer.Yes);
                _voiceApprovals.Remove(open);
                if (decided)
                {
                    Transition(VoiceTrigger.ApprovalAnswered);
                    Publish();
                    return;
                }
            }
        }

        Transition(VoiceTrigger.ApprovalStillOpen);
        _approvalDeadline = _frame + _limits.ApprovalTimeoutFrames;
        var hint = open is null
            ? (Arabic() ? "عندي أكثر من طلب. استخدم Desktop أو Telegram." : "More than one request is waiting. Use the Desktop or Telegram.")
            : answer == VoiceAnswer.None
                ? (Arabic() ? "ما فهمت. قول نعم أو لا." : "I did not catch that. Say yes or no.")
                : (Arabic() ? "هذا الإجراء يحتاج Telegram أو Desktop." : "That one needs Telegram or the Desktop.");
        EnqueueSpeech(hint, false);
        Publish();
    }

    // ------------------------------------------------------------------ the Brain's answer

    private void OnReply(int turn, VoiceTurnResult? reply, long brainMs, long turnMs)
    {
        _metrics = _metrics with { BrainMs = brainMs, TurnMs = turnMs, Turns = _metrics.Turns + 1 };
        if (turn != _latestTurn || _machine.State is VoiceState.Disabled or VoiceState.Muted)
        {
            // A newer utterance replaced this turn: its reply is on the screen but is not spoken any more.
            Publish();
            return;
        }

        var text = reply is null ? string.Empty : VoiceReplyShaper.Shape(reply.Text, _limits.MaxSpokenCharacters);
        if (reply is { Failed: true } && text.Length == 0)
        {
            text = Arabic() ? "ما قدرتش أنفذ هذا الطلب." : "I could not do that.";
        }

        if (text.Length == 0)
        {
            if (_machine.State is VoiceState.Thinking or VoiceState.AwaitingApproval)
            {
                Transition(VoiceTrigger.ReplySilent);
                BeginListening();
            }

            Publish();
            return;
        }

        _said = _settings.ShowTranscript ? Clip(text, 140) : null;
        _log($"voice: response ready ({brainMs} ms, route {reply?.Route ?? "none"})");
        EnqueueSpeech(text, countAsReply: true);
        Publish();
    }

    // ------------------------------------------------------------------ approvals raised by the Brain

    private void OnApprovalRaised(VoiceApproval approval)
    {
        if (!approval.FromVoice || _machine.State is VoiceState.Disabled or VoiceState.Muted)
        {
            return;
        }

        _voiceApprovals.RemoveAll(a => a.Id == approval.Id);
        _voiceApprovals.Add(approval);
        _approvalDeadline = long.MaxValue;
        CutSpeech();
        Transition(VoiceTrigger.ApprovalNeeded);
        var kind = VoiceApprovalRules.Classify(approval.Summary);
        EnqueueSpeech(VoiceApprovalRules.Prompt(approval.Summary, kind), false);
        Publish();
    }

    private void OnApprovalResolved(string id)
    {
        if (_voiceApprovals.RemoveAll(a => a.Id == id) == 0)
        {
            return;
        }

        if (_voiceApprovals.Count == 0 && _machine.State == VoiceState.AwaitingApproval)
        {
            Transition(VoiceTrigger.ApprovalClosed);
        }

        Publish();
    }

    // ------------------------------------------------------------------ speaking

    private void EnqueueSpeech(string text, bool countAsReply)
    {
        if (string.IsNullOrWhiteSpace(text) || _parts.Tts is null || _parts.Tts.Health == ComponentHealth.Unavailable || !_parts.Output.IsAvailable)
        {
            // Nothing can be said (no TTS, no speaker): the text is on the screen and the state is not left waiting for audio.
            if (countAsReply && _machine.State is VoiceState.Thinking or VoiceState.AwaitingApproval)
            {
                Transition(VoiceTrigger.ReplySilent);
                BeginListening();
            }

            return;
        }

        if (!VoiceStateMachine.CanApply(_machine.State, VoiceTrigger.SpeakStarted) && _machine.State != VoiceState.Speaking)
        {
            return;
        }

        Interlocked.Increment(ref _pendingSpeech);
        _speech.Writer.TryWrite(new SpeechItem(text, Volatile.Read(ref _speechGeneration), countAsReply ? _time.GetTimestamp() : 0));
    }

    private async Task RunSpeakerAsync()
    {
        try
        {
            await foreach (var item in _speech.Reader.ReadAllAsync(_stop.Token))
            {
                await SpeakAsync(item);
                if (Interlocked.Decrement(ref _pendingSpeech) <= 0)
                {
                    Interlocked.Exchange(ref _pendingSpeech, 0);
                    Post(OnSpeakFinished);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SpeakAsync(SpeechItem item)
    {
        var tts = _parts.Tts;
        if (tts is null || item.Generation != Volatile.Read(ref _speechGeneration))
        {
            return;
        }

        var token = _speechCts.Token;
        var chunks = VoiceReplyShaper.Chunks(item.Text);
        Task<AudioClip?>? next = null;
        var first = true;
        for (var i = 0; i < chunks.Count; i++)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (i == 0)
            {
                _log("voice: tts started");
            }

            var current = next ?? Synthesize(tts, chunks[i], token);
            next = i + 1 < chunks.Count ? Synthesize(tts, chunks[i + 1], token) : null;
            var clip = await current;
            if (clip is null || token.IsCancellationRequested || item.Generation != Volatile.Read(ref _speechGeneration))
            {
                return;
            }

            if (first)
            {
                first = false;
                if (item.ReplyStartedTicks != 0)
                {
                    var firstAudio = (long)_time.GetElapsedTime(item.ReplyStartedTicks).TotalMilliseconds;
                    Post(() => _metrics = _metrics with { TtsFirstAudioMs = firstAudio });
                }

                var isReply = item.ReplyStartedTicks != 0;
                Post(() => OnSpeakStarted(isReply));
            }

            try
            {
                if (i == 0)
                {
                    _log("voice: playback started");
                }

                var playStarted = _time.GetTimestamp();
                var completed = await _parts.Output.PlayAsync(clip, _settings.Volume, token);
                var playedMs = (long)_time.GetElapsedTime(playStarted).TotalMilliseconds;
                if (!completed)
                {
                    _log($"voice: playback stopped after {playedMs} ms of {(long)clip.Duration.TotalMilliseconds} ms (chunk {i + 1}/{chunks.Count})");
                    return;
                }

                _log($"voice: playback chunk {i + 1}/{chunks.Count} done ({playedMs} ms played of {(long)clip.Duration.TotalMilliseconds} ms, {chunks[i].Length} characters)");
                if (i == chunks.Count - 1)
                {
                    _log("voice: playback completed");
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception failure)
            {
                _log("voice: playback failed " + failure.GetType().Name);
                Post(() =>
                {
                    _ttsFailed = true;
                    _notice = "The speaker failed.";
                    Publish();
                });
                return;
            }
            finally
            {
                Array.Clear(clip.Pcm);
            }
        }
    }

    private async Task<AudioClip?> Synthesize(ITtsProvider tts, string text, CancellationToken token)
    {
        var arabic = VoiceGrammar.IsArabic(text);
        var options = new TtsOptions(arabic ? "ar" : "en", arabic ? _settings.ArabicVoice : _settings.EnglishVoice, _settings.SpeechRate);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var clip = await tts.SynthesizeAsync(text, options, timeout.Token);
            if (_ttsFailed)
            {
                Post(() =>
                {
                    _ttsFailed = false;
                    Publish();
                });
            }

            return clip;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception failure)
        {
            _log("voice: tts failed: " + VoiceFailureText.Log(failure));
            Post(() =>
            {
                _ttsFailed = true;
                _notice = VoiceFailureText.Owner(failure, arabic, "tts") + (arabic ? " الإجابة على الشاشة." : " The answer is on the screen.");
                Publish();
            });
            return null;
        }
    }

    private void OnSpeakStarted(bool isReply)
    {
        // A reply is long enough to be echoed back for a while; a short acknowledgement is answered by the owner at once.
        _graceFrames = isReply ? _limits.BargeInGraceFrames : 0;
        if (_machine.State == VoiceState.Speaking)
        {
            return;
        }

        if (!Transition(VoiceTrigger.SpeakStarted))
        {
            // The state moved on (the owner spoke, voice was muted): whatever was about to be said is dropped.
            CutSpeech();
        }

        _bargeRun = 0;
        _speakFrames = 0;
        _echoPeak = 0;
    }

    private void OnSpeakFinished()
    {
        _bargeRun = 0;
        switch (_machine.State)
        {
            case VoiceState.Thinking or VoiceState.Transcribing:
                // Nothing could be said (synthesis failed): the answer is on the screen and the conversation stays open.
                Transition(VoiceTrigger.ReplySilent);
                BeginListening();
                break;
            case VoiceState.AwaitingApproval when _voiceApprovals.Count == 0:
                Transition(VoiceTrigger.ReplySilent);
                BeginListening();
                break;
            case VoiceState.Speaking:
                // The tail of OMI own voice is ignored for a moment, and nothing of it is kept.
                _cooldownUntil = _frame + _limits.PostSpeechCooldownFrames;
                _parts.Vad.Reset();
                if (_voiceApprovals.Count > 0)
                {
                    Transition(VoiceTrigger.ApprovalNeeded);
                    _approvalDeadline = _frame + _limits.ApprovalTimeoutFrames;
                }
                else
                {
                    Transition(VoiceTrigger.SpeakFinished);
                    BeginListening();
                }

                break;
            case VoiceState.Interrupted:
                Transition(VoiceTrigger.SpeakFinished);
                BeginListening();
                break;
        }
    }

    /// <summary>The owner spoke over OMI: speech stops at once, the command is untouched, the owner is heard.</summary>
    private void BargeIn()
    {
        var measured = (long)_time.GetElapsedTime(_bargeStartTicks).TotalMilliseconds + _limits.BargeInFrames * VoiceAudio.FrameMilliseconds;
        CutSpeech();
        Transition(VoiceTrigger.BargeIn);
        _metrics = _metrics with { BargeInMs = measured, Interruptions = _metrics.Interruptions + 1 };
        // The VAD is already inside the owner utterance: it ends the same way a normal one does.
        Transition(VoiceTrigger.Resume);
        _bargeRun = 0;
        Publish();
    }

    private void CutSpeech([System.Runtime.CompilerServices.CallerMemberName] string reason = "")
    {
        if (_machine.State == VoiceState.Speaking)
        {
            _log("voice: speech cut (" + reason + ")");
        }

        Interlocked.Increment(ref _speechGeneration);
        var old = Interlocked.Exchange(ref _speechCts, new CancellationTokenSource());
        old.Cancel();
        _parts.Output.Stop();
        while (_speech.Reader.TryRead(out _))
        {
            Interlocked.Decrement(ref _pendingSpeech);
        }

        if (Volatile.Read(ref _pendingSpeech) < 0)
        {
            Interlocked.Exchange(ref _pendingSpeech, 0);
        }
    }

    // ------------------------------------------------------------------ modes

    private void SetModeInternal(VoiceMode mode)
    {
        _settings = _settings with { Mode = mode };
        ApplyMode(mode);
    }

    private void ApplyMode(VoiceMode mode, bool restartInput = false)
    {
        switch (mode)
        {
            case VoiceMode.Off:
                CutSpeech();
                _parts.Input.Stop();
                _parts.Vad.Reset();
                _ptt = false;
                _voiceApprovals.Clear();
                _pttBuffer = [];
                Transition(VoiceTrigger.Disable);
                break;
            case VoiceMode.Mute:
                // Mute truly stops capture: the device is closed, not merely ignored.
                CutSpeech();
                _parts.Input.Stop();
                _parts.Vad.Reset();
                _ptt = false;
                _pttBuffer = [];
                Transition(VoiceTrigger.Mute);
                break;
            case VoiceMode.Enabled:
                if (!EnsureCapture(restartInput))
                {
                    return;
                }

                if (_machine.State == VoiceState.Disabled)
                {
                    Transition(VoiceTrigger.Enable);
                }
                else if (_machine.State == VoiceState.Muted)
                {
                    Transition(VoiceTrigger.Unmute);
                }
                else if (_machine.State == VoiceState.Sleeping)
                {
                    Transition(VoiceTrigger.WakeUp);
                }

                break;
            case VoiceMode.Sleep:
                if (!EnsureCapture(restartInput))
                {
                    return;
                }

                if (_machine.State == VoiceState.Disabled)
                {
                    Transition(VoiceTrigger.Enable);
                }
                else if (_machine.State == VoiceState.Muted)
                {
                    Transition(VoiceTrigger.Unmute);
                }

                CutSpeech();
                Transition(VoiceTrigger.Sleep);
                break;
        }

        _notice = null;
        Publish();
    }

    private bool EnsureCapture(bool restart)
    {
        if (restart)
        {
            _parts.Input.Stop();
        }

        if (_parts.Input.IsCapturing)
        {
            return true;
        }

        if (_parts.Input.Start(_settings.Microphone) || (_settings.Microphone is not null && _parts.Input.Start(null)))
        {
            _parts.Vad.Reset();
            _log("voice: mic opened" + (_parts.Input.DeviceName is null ? " (default device)" : " (selected device)"));
            return true;
        }

        FaultInput("No microphone is available.");
        return false;
    }

    private void BeginPushToTalk()
    {
        if (_machine.State is VoiceState.Disabled or VoiceState.Muted or VoiceState.Error or VoiceState.Recovering)
        {
            _notice = _machine.State == VoiceState.Muted ? "The microphone is muted." : "Voice is off.";
            Publish();
            return;
        }

        if (!_parts.Input.IsCapturing && !EnsureCapture(false))
        {
            return;
        }

        if (_machine.State == VoiceState.Speaking)
        {
            CutSpeech();
            Transition(VoiceTrigger.BargeIn);
            Transition(VoiceTrigger.Resume);
        }
        else if (!Transition(VoiceTrigger.PushToTalkStart))
        {
            Transition(VoiceTrigger.SpeechStarted);
        }

        _ptt = true;
        _pttBuffer = [];
        _parts.Vad.Reset();
        Publish();
    }

    private void EndPushToTalk()
    {
        if (!_ptt)
        {
            return;
        }

        _ptt = false;
        var frames = _pttBuffer;
        _pttBuffer = [];
        _speechEndTicks = _time.GetTimestamp();
        if (frames.Count < _limits.MinSpeechFrames || _machine.State != VoiceState.SpeechDetected)
        {
            foreach (var frame in frames)
            {
                Array.Clear(frame);
            }

            if (_machine.State == VoiceState.SpeechDetected)
            {
                Transition(VoiceTrigger.SpeechDiscarded);
                BeginListening();
            }

            return;
        }

        var total = 0;
        foreach (var frame in frames)
        {
            total += frame.Length;
        }

        var segment = new byte[total];
        var offset = 0;
        foreach (var frame in frames)
        {
            Buffer.BlockCopy(frame, 0, segment, offset, frame.Length);
            offset += frame.Length;
            Array.Clear(frame);
        }

        if (Transition(VoiceTrigger.SpeechEnded))
        {
            Transcribe(segment);
        }
    }

    // ------------------------------------------------------------------ devices and recovery

    private void OnInputLost() => Post(() =>
    {
        _log("voice: microphone lost");
        if (_machine.State is VoiceState.Disabled or VoiceState.Muted)
        {
            return;
        }

        _parts.Input.Stop();
        _parts.Vad.Reset();
        // The default device is tried first (it is the one the owner has now); only if that fails is it an error.
        if (_parts.Input.Start(null))
        {
            _notice = "The microphone changed. Using the default device.";
            Publish();
            return;
        }

        FaultInput("The microphone was disconnected.");
    });

    private void OnOutputLost() => Post(() =>
    {
        _log("voice: speaker lost");
        CutSpeech();
        _ttsFailed = true;
        _notice = "The speaker is not available. Answers stay on the screen.";
        if (_machine.State == VoiceState.Speaking)
        {
            Transition(VoiceTrigger.StopSpeaking);
            BeginListening();
        }

        Publish();
    });

    private void FaultInput(string notice)
    {
        _notice = notice;
        if (_machine.State != VoiceState.Disabled)
        {
            Transition(VoiceTrigger.Fault);
        }

        Publish();
        StartRecovery();
    }

    private void StartRecovery()
    {
        if (_recovering)
        {
            return;
        }

        _recovering = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var delays = new[] { 2, 4, 8, 15, 30 };
                for (var attempt = 0; !_stop.IsCancellationRequested; attempt++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(delays[Math.Min(attempt, delays.Length - 1)]), _stop.Token);
                    var recovered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Post(() =>
                    {
                        if (_machine.State != VoiceState.Error)
                        {
                            recovered.TrySetResult(true);
                            return;
                        }

                        Transition(VoiceTrigger.Recover);
                        var ok = _parts.Input.Start(_settings.Microphone) || _parts.Input.Start(null);
                        if (ok)
                        {
                            _parts.Vad.Reset();
                            Transition(VoiceTrigger.Recovered);
                            if (_settings.Mode == VoiceMode.Sleep)
                            {
                                Transition(VoiceTrigger.Sleep);
                            }

                            _notice = null;
                        }
                        else
                        {
                            Transition(VoiceTrigger.Fault);
                        }

                        Publish();
                        recovered.TrySetResult(ok);
                    });
                    if (await recovered.Task.WaitAsync(_stop.Token))
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _recovering = false;
            }
        });
    }

    // ------------------------------------------------------------------ state and snapshot

    private bool Transition(VoiceTrigger trigger)
    {
        var changed = _machine.TryApply(trigger, out var previous);
        if (changed && previous != _machine.State)
        {
            _log($"voice: {previous} -> {_machine.State} ({trigger})");
            Publish();
        }

        return changed;
    }

    private void BeginListening()
    {
        if (_machine.State == VoiceState.Listening)
        {
            _listenDeadline = _frame + _limits.ListenTimeoutFrames;
        }
    }

    private bool Arabic() => !string.Equals(_settings.Language, "en", StringComparison.OrdinalIgnoreCase);

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..length] + "…";

    private VoiceHealth Health()
    {
        var wake = _parts.Wake is null ? ComponentHealth.Unavailable : _settings.WakeWordEnabled ? _parts.Wake.Health : ComponentHealth.Degraded;
        var stt = _parts.Stt is null ? ComponentHealth.Unavailable : _sttFailed ? ComponentHealth.Degraded : _parts.Stt.Health;
        var tts = _parts.Tts is null ? ComponentHealth.Unavailable : _ttsFailed ? ComponentHealth.Degraded : _parts.Tts.Health;
        var mic = _machine.State is VoiceState.Error or VoiceState.Recovering ? DeviceHealth.Missing
            : _parts.Input.IsCapturing || _machine.State is VoiceState.Disabled or VoiceState.Muted ? DeviceHealth.Connected
            : DeviceHealth.Missing;
        var speaker = _parts.Output.IsAvailable ? DeviceHealth.Connected : DeviceHealth.Missing;
        var overall = _machine.State == VoiceState.Disabled ? VoiceOverall.Disabled
            : _machine.State is VoiceState.Error ? VoiceOverall.Error
            : stt == ComponentHealth.Ready && tts == ComponentHealth.Ready && wake == ComponentHealth.Ready && mic == DeviceHealth.Connected
              && speaker == DeviceHealth.Connected ? VoiceOverall.Ready
            : VoiceOverall.Degraded;
        return new VoiceHealth(wake, _parts.Vad.Health, stt, tts, mic, speaker, overall);
    }

    private void Publish()
    {
        var state = _machine.State;
        var snapshot = new VoiceSnapshot(
            state,
            _settings.Mode,
            Health(),
            _metrics,
            _parts.Wake?.Phrase ?? _settings.WakePhrase,
            _heard,
            _said,
            _notice,
            _parts.Input.IsCapturing && state is not (VoiceState.Disabled or VoiceState.Muted),
            _ptt,
            _parts.Input.DeviceName,
            _parts.Output.DeviceName);
        Volatile.Write(ref _snapshot, snapshot);
        Changed?.Invoke(snapshot);
    }

    private sealed record SpeechItem(string Text, int Generation, long ReplyStartedTicks);
}