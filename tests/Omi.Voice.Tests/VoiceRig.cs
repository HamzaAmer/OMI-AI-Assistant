using System.Collections.Concurrent;

namespace Omi.Voice.Tests;

internal static class Pcm
{
    public static byte[] Frame(short amplitude)
    {
        var frame = new byte[VoiceAudio.FrameBytes];
        for (var i = 0; i < VoiceAudio.FrameSamples; i++)
        {
            // A square wave of the given amplitude: its RMS equals the amplitude, so levels are exact and deterministic.
            var sample = (short)(i % 2 == 0 ? amplitude : -amplitude);
            frame[2 * i] = (byte)(sample & 0xFF);
            frame[2 * i + 1] = (byte)((sample >> 8) & 0xFF);
        }

        return frame;
    }

    public static byte[] Quiet() => Frame(0);

    public static byte[] Loud() => Frame(9000);
}

internal sealed class FakeInput : IAudioInput
{
    public int Starts;
    public int Stops;
    public bool StartSucceeds = true;
    public bool DefaultStartSucceeds = true;
    public readonly List<string?> StartedWith = [];

    public bool IsCapturing { get; private set; }

    public string? DeviceName { get; private set; }

    public event Action<byte[]>? Frame;

    public event Action? Lost;

    public IReadOnlyList<string> Devices() => ["Fake Mic", "Second Mic"];

    public bool Start(string? device)
    {
        StartedWith.Add(device);
        var ok = device is null ? DefaultStartSucceeds : StartSucceeds;
        if (ok)
        {
            Starts++;
            IsCapturing = true;
            DeviceName = device;
        }

        return ok;
    }

    public void Stop()
    {
        if (IsCapturing)
        {
            Stops++;
        }

        IsCapturing = false;
    }

    public void Push(byte[] frame)
    {
        if (IsCapturing)
        {
            Frame?.Invoke(frame);
        }
    }

    public void Lose()
    {
        IsCapturing = false;
        Lost?.Invoke();
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeOutput : IAudioOutput
{
    private TaskCompletionSource<bool> _playing = new();
    public readonly ConcurrentQueue<int> Played = new();
    public int StopCalls;
    public bool Available = true;
    public bool AutoComplete = true;
    public bool ThrowOnPlay;
    private double _level;

    public string? DeviceName { get; private set; }

    public bool IsAvailable => Available;

    public double Level
    {
        get => Volatile.Read(ref _level);
        set => Volatile.Write(ref _level, value);
    }

    public event Action? Lost;

    public IReadOnlyList<string> Devices() => ["Fake Speakers"];

    public void Select(string? device) => DeviceName = device;

    public async Task<bool> PlayAsync(AudioClip clip, double volume, CancellationToken cancellationToken)
    {
        if (ThrowOnPlay)
        {
            throw new InvalidOperationException("device gone");
        }

        Played.Enqueue(clip.Pcm.Length);
        if (AutoComplete)
        {
            return true;
        }

        _playing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => _playing.TrySetResult(false));
        return await _playing.Task;
    }

    public void Finish() => _playing.TrySetResult(true);

    public void Stop()
    {
        Interlocked.Increment(ref StopCalls);
        _playing.TrySetResult(false);
    }

    public void Disconnect() => Lost?.Invoke();

    public void Dispose()
    {
    }
}

internal sealed class FakeWake : IWakeWordProvider
{
    public int Calls;
    public Func<byte[], bool> Detect = _ => true;
    public ComponentHealth State = ComponentHealth.Ready;

    public string Name => "fake-wake";

    public ComponentHealth Health => State;

    public string Phrase { get; private set; } = "Omi";

    public Task<WakeResult> DetectAsync(byte[] segment, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(new WakeResult(Detect(segment), 0.9));
    }

    public void Configure(string phrase) => Phrase = phrase;
}

internal sealed class FakeStt : ISttProvider
{
    public readonly ConcurrentQueue<string> Script = new();
    public readonly ConcurrentQueue<string> Languages = new();
    public int Calls;
    public int DelayMs { get; set; }
    public Exception? Fail;
    public bool Hang;
    public ComponentHealth State = ComponentHealth.Ready;

    public string Name => "fake-stt";

    public ComponentHealth Health => State;

    public async Task<SttResult> TranscribeAsync(byte[] pcm16Mono16k, SttOptions options, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        Languages.Enqueue(options.Language);
        if (Hang)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (DelayMs > 0)
        {
            await Task.Delay(DelayMs, cancellationToken);
        }

        if (Fail is not null)
        {
            throw Fail;
        }

        return new SttResult(Script.TryDequeue(out var text) ? text : string.Empty, null);
    }
}

internal sealed class FakeTts : ITtsProvider
{
    public readonly ConcurrentQueue<string> Said = new();
    public readonly ConcurrentQueue<string> Languages = new();
    public int DelayMs { get; set; }
    public Exception? Fail;
    public ComponentHealth State = ComponentHealth.Ready;

    public string Name => "fake-tts";

    public ComponentHealth Health => State;

    public async Task<AudioClip> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken)
    {
        Said.Enqueue(text);
        Languages.Enqueue(options.Language);
        if (DelayMs > 0)
        {
            await Task.Delay(DelayMs, cancellationToken);
        }

        if (Fail is not null)
        {
            throw Fail;
        }

        return new AudioClip(new byte[3200], 16_000);
    }
}

internal sealed class FakeBrain : IVoiceBrainPort
{
    public readonly ConcurrentQueue<string> Heard = new();
    public Func<string, string> Reply = text => "تمام";
    public int Calls;
    public TaskCompletionSource<bool>? Gate;
    public bool Fail;

    public async Task<VoiceTurnResult> RunTurnAsync(string text, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        Heard.Enqueue(text);
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return Fail ? new VoiceTurnResult(string.Empty, true, "error") : new VoiceTurnResult(Reply(text), false, "local");
    }
}

internal sealed class FakeApprovals : IVoiceApprovals
{
    public readonly List<(string Id, bool Approve)> Decisions = [];
    public bool DecideResult = true;
    private readonly List<VoiceApproval> _pending = [];

    public event Action<VoiceApproval>? Raised;

    public event Action<string>? Resolved;

    public IReadOnlyList<VoiceApproval> Pending() => [.. _pending];

    public bool Decide(string id, bool approve)
    {
        Decisions.Add((id, approve));
        return DecideResult;
    }

    public void Raise(string id, string summary, bool fromVoice = true)
    {
        var approval = new VoiceApproval(id, summary, fromVoice);
        _pending.Add(approval);
        Raised?.Invoke(approval);
    }

    public void Resolve(string id)
    {
        _pending.RemoveAll(a => a.Id == id);
        Resolved?.Invoke(id);
    }
}

/// <summary>A started voice controller with fakes for every port, driven by synthetic frames.</summary>
internal sealed class VoiceRig : IAsyncDisposable
{
    public readonly FakeInput Input = new();
    public readonly FakeOutput Output = new();
    public readonly FakeWake Wake = new();
    public readonly FakeStt Stt = new();
    public readonly FakeTts Tts = new();
    public readonly FakeBrain Brain = new();
    public readonly FakeApprovals Approvals = new();
    public readonly VoiceController Controller;
    public readonly ConcurrentQueue<VoiceState> States = new();
    public readonly List<string> Log = [];

    public VoiceRig(
        VoiceSettings? settings = null,
        VoiceLimits? limits = null,
        bool withStt = true,
        bool withTts = true,
        bool withWake = true,
        IWakeWordProvider? wake = null,
        IVoiceBrainPort? brain = null)
    {
        var parts = new VoiceControllerParts(
            Input, Output, new EnergyVad(limits), withWake ? wake ?? Wake : null, withStt ? Stt : null, withTts ? Tts : null, brain ?? Brain, Approvals);
        Controller = new VoiceController(parts, settings ?? new VoiceSettings { Mode = VoiceMode.Enabled, SpeakAcknowledgement = false }, limits, log: line =>
        {
            lock (Log)
            {
                Log.Add(line);
            }
        });
        Controller.Changed += snapshot =>
        {
            if (States.IsEmpty || States.Last() != snapshot.State)
            {
                States.Enqueue(snapshot.State);
            }
        };
        Controller.Start();
    }

    public VoiceState State => Controller.State;

    /// <summary>One spoken utterance: loud frames, then enough silence for the VAD to end it. Also settles noise floor first.</summary>
    public void Utterance(int loudFrames = 20, int silenceFrames = 36)
    {
        for (var i = 0; i < 4; i++)
        {
            Input.Push(Pcm.Quiet());
        }

        for (var i = 0; i < loudFrames; i++)
        {
            Input.Push(Pcm.Loud());
        }

        for (var i = 0; i < silenceFrames; i++)
        {
            Input.Push(Pcm.Quiet());
        }
    }

    public void Silence(int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            Input.Push(Pcm.Quiet());
        }
    }

    public async Task Until(Func<bool> condition, int seconds = 8)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not reached; state " + Controller.State + "; states " + string.Join(",", States));
            }

            await Task.Delay(5);
        }
    }

    public Task UntilState(VoiceState state, int seconds = 8) => Until(() => Controller.State == state, seconds);

    /// <summary>Gets to Listening with the wake word, the way the owner would.</summary>
    public async Task WakeAsync()
    {
        await UntilState(VoiceState.WakeListening);
        Utterance();
        await UntilState(VoiceState.Listening);
    }

    public async ValueTask DisposeAsync() => await Controller.StopAsync();
}