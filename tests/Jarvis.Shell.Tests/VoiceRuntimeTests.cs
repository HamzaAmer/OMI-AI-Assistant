using System.Collections.Concurrent;
using Jarvis.Infrastructure.Voice;
using Jarvis.Runtime;
using Jarvis.Voice;

namespace Jarvis.Shell.Tests;

internal static class VoicePcm
{
    public static byte[] Frame(short amplitude)
    {
        var frame = new byte[VoiceAudio.FrameBytes];
        for (var i = 0; i < VoiceAudio.FrameSamples; i++)
        {
            var sample = (short)(i % 2 == 0 ? amplitude : -amplitude);
            frame[2 * i] = (byte)(sample & 0xFF);
            frame[2 * i + 1] = (byte)((sample >> 8) & 0xFF);
        }

        return frame;
    }
}

internal sealed class VoiceFakes
{
    public readonly Mic Input = new();
    public readonly Speaker Output = new();
    public readonly Wake WakeWord = new();
    public readonly Stt Recognizer = new();
    public readonly Tts Synthesizer = new();

    public void Utterance()
    {
        for (var i = 0; i < 4; i++)
        {
            Input.Push(VoicePcm.Frame(0));
        }

        for (var i = 0; i < 20; i++)
        {
            Input.Push(VoicePcm.Frame(9000));
        }

        for (var i = 0; i < 36; i++)
        {
            Input.Push(VoicePcm.Frame(0));
        }
    }

    public VoiceRuntime Build(RuntimeFixture f, VoiceBridge bridge)
    {
        var settings = VoiceSettingsStore.Load(f.Directory) with { SpeakAcknowledgement = false };
        var parts = new VoiceControllerParts(Input, Output, new EnergyVad(), WakeWord, Recognizer, Synthesizer, bridge, bridge);
        Runtime = new VoiceRuntime(new VoiceController(parts, settings), settings, f.Directory, _ => { });
        return Runtime;
    }

    public VoiceRuntime? Runtime { get; private set; }

    internal sealed class Mic : IAudioInput
    {
        public bool StartSucceeds = true;
        public int Starts;

        public bool IsCapturing { get; private set; }

        public string? DeviceName => null;

        public event Action<byte[]>? Frame;

        public event Action? Lost;

        public IReadOnlyList<string> Devices() => ["Test Mic"];

        public bool Start(string? device)
        {
            if (!StartSucceeds)
            {
                return false;
            }

            Starts++;
            IsCapturing = true;
            return true;
        }

        public void Stop() => IsCapturing = false;

        public void Push(byte[] frame)
        {
            if (IsCapturing)
            {
                Frame?.Invoke(frame);
            }
        }

        public void Dispose()
        {
            _ = Lost;
        }
    }

    internal sealed class Speaker : IAudioOutput
    {
        public int Plays;

        public string? DeviceName => null;

        public bool IsAvailable => true;

        public double Level => 0;

        public event Action? Lost;

        public IReadOnlyList<string> Devices() => ["Test Speakers"];

        public void Select(string? device)
        {
            _ = Lost;
        }

        public Task<bool> PlayAsync(AudioClip clip, double volume, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Plays);
            return Task.FromResult(true);
        }

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }

    internal sealed class Wake : IWakeWordProvider
    {
        public string Name => "test";

        public ComponentHealth Health => ComponentHealth.Ready;

        public string Phrase => "Jarvis";

        public Task<WakeResult> DetectAsync(byte[] segment, CancellationToken cancellationToken) => Task.FromResult(new WakeResult(true, 0.9));

        public void Configure(string phrase)
        {
        }
    }

    internal sealed class Stt : ISttProvider
    {
        public readonly ConcurrentQueue<string> Script = new();
        public int Calls;
        public bool Fail;
        public Exception? Throws;

        public string Name => "test";

        public ComponentHealth Health => ComponentHealth.Ready;

        public Task<SttResult> TranscribeAsync(byte[] pcm16Mono16k, SttOptions options, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (Throws is not null)
            {
                throw Throws;
            }

            if (Fail)
            {
                throw new VoiceProviderException(VoiceFailureKind.ProviderUnavailable, "stt down");
            }

            return Task.FromResult(new SttResult(Script.TryDequeue(out var text) ? text : string.Empty, null));
        }
    }

    internal sealed class Tts : ITtsProvider
    {
        public readonly ConcurrentQueue<string> Said = new();

        public string Name => "test";

        public ComponentHealth Health => ComponentHealth.Ready;

        public Task<AudioClip> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken)
        {
            Said.Enqueue(text);
            return Task.FromResult(new AudioClip(new byte[1600], 16_000));
        }
    }
}

/// <summary>Voice as a transport of the always-on runtime: with the Desktop closed, with Telegram beside it, across a restart.</summary>
public class VoiceRuntimeTests
{
    private static async Task<(RuntimeFixture F, VoiceFakes Fakes)> StartAsync(VoiceMode? mode = null, Func<string, bool>? fail = null)
    {
        var f = RuntimeFixture.Create();
        var fakes = new VoiceFakes();
        if (mode is { } initial)
        {
            VoiceSettingsStore.Save(f.Directory, new VoiceSettings { Mode = initial, SpeakAcknowledgement = false });
        }

        f.VoiceFactory = bridge => fakes.Build(f, bridge);
        Assert.NotNull(f.StartRuntime(fail: fail, polling: true));
        await ShellRig.Until(() => f.App!.Service.Health().Online);
        return (f, fakes);
    }

    [Fact]
    public async Task Voice_works_with_the_desktop_closed_and_a_spoken_memory_command_is_saved_through_the_same_brain()
    {
        var (f, fakes) = await StartAsync(VoiceMode.Enabled, fail: _ => true);
        await using var _ = f;
        Assert.Equal(0, f.App!.Service.ClientCount);
        fakes.Recognizer.Script.Enqueue("احفظ أني نفضل العربية");
        await ShellRig.Until(() => fakes.Runtime is { Controller.State: VoiceState.WakeListening }, 15);
        fakes.Utterance();
        await ShellRig.Until(() => fakes.Runtime is { Controller.State: VoiceState.Listening }, 15);
        fakes.Utterance();

        await ShellRig.Until(() => !fakes.Synthesizer.Said.IsEmpty, 15);
        Assert.Contains("حفظتها", fakes.Synthesizer.Said.First());
        Assert.NotEmpty(f.Memory.List());
        Assert.True(fakes.Output.Plays >= 1);
    }

    [Fact]
    public async Task A_desktop_that_connects_later_sees_the_voice_state_and_its_buttons_control_the_runtime_voice()
    {
        var (f, fakes) = await StartAsync();
        await using var _ = f;
        var (core, runtime) = await f.OpenDesktopAsync();

        await ShellRig.Until(() => core.VoiceAvailable, 10);
        Assert.Equal("Off", core.Voice!.Mode);
        core.VoiceCommand("enable");

        await ShellRig.Until(() => core.Voice is { State: "WakeListening" }, 10);
        Assert.True(fakes.Input.IsCapturing);
        Assert.Equal(OrbState.Idle, core.Orb);

        // A second window that opens later is brought up to date.
        var (second, _) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => second.Voice is { State: "WakeListening" }, 10);
        core.VoiceCommand("mute");
        await ShellRig.Until(() => core.Voice is { State: "Muted" } && !fakes.Input.IsCapturing, 10);
        Assert.True(core.VoiceMuted);
        await f.CloseDesktopAsync(runtime);
    }

    [Fact]
    public async Task Push_to_talk_from_the_desktop_runs_a_turn_and_the_desktop_sees_it_as_a_voice_command()
    {
        var (f, fakes) = await StartAsync(VoiceMode.Enabled);
        await using var _ = f;
        var (core, _) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => core.Voice is { State: "WakeListening" }, 10);
        fakes.Recognizer.Script.Enqueue("احفظ أني نفضل العربية");

        core.VoiceCommand("ptt-start");
        await ShellRig.Until(() => core.Voice is { PushToTalk: true }, 10);
        for (var i = 0; i < 30; i++)
        {
            fakes.Input.Push(VoicePcm.Frame(9000));
        }

        core.VoiceCommand("ptt-stop");

        await ShellRig.Until(() => core.Conversation.Any(c => c.FromVoice), 15);
        await ShellRig.Until(() => f.Memory.List().Count > 0, 15);
    }

    [Fact]
    public async Task Telegram_and_voice_run_side_by_side_without_affecting_each_other()
    {
        var (f, fakes) = await StartAsync(VoiceMode.Enabled);
        await using var _ = f;
        await ShellRig.Until(() => fakes.Input.IsCapturing, 10);

        await f.TelegramSays("احفظ أني نفضل الردود المختصرة");

        await ShellRig.Until(() => f.Api.Sent.Any(m => m.Text.Contains("حفظتها")), 10);
        Assert.True(fakes.Input.IsCapturing);
        Assert.Equal(0, fakes.Recognizer.Calls);
    }

    [Fact]
    public async Task The_voice_mode_survives_a_runtime_restart_and_comes_back_listening()
    {
        var (f, fakes) = await StartAsync();
        await using var _ = f;
        var (core, runtime) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => core.VoiceAvailable, 10);
        core.VoiceCommand("enable");
        await ShellRig.Until(() => core.Voice is { State: "WakeListening" }, 10);
        await ShellRig.Until(() => VoiceSettingsStore.Load(f.Directory).Mode == VoiceMode.Enabled, 10);
        await f.CloseDesktopAsync(runtime);
        await f.App!.DisposeAsync();
        await ShellRig.Until(() => !fakes.Input.IsCapturing, 10);

        var again = new VoiceFakes();
        f.VoiceFactory = bridge => again.Build(f, bridge);
        Assert.NotNull(f.StartRuntime());

        await ShellRig.Until(() => again.Input.IsCapturing, 20);
        Assert.Equal(VoiceMode.Enabled, VoiceSettingsStore.Load(f.Directory).Mode);
    }

    [Fact]
    public async Task A_voice_failure_does_not_take_the_runtime_down_and_text_commands_keep_working()
    {
        var (f, fakes) = await StartAsync(VoiceMode.Enabled);
        await using var _ = f;
        fakes.Input.StartSucceeds = false;
        fakes.Recognizer.Fail = true;
        var (core, _) = await f.OpenDesktopAsync();
        await ShellRig.Until(() => core.VoiceAvailable, 10);

        fakes.Utterance();
        await Task.Delay(200);
        var command = await RunAsync(core, "احفظ أني نفضل العربية");

        Assert.NotNull(command);
        await ShellRig.Until(() => f.Memory.List().Count > 0, 10);
        Assert.True(f.App!.Service.Health().Online);
    }

    private static async Task<CommandViewModel?> RunAsync(ShellCore core, string text)
    {
        var command = core.Submit(text);
        await ShellRig.Until(() => command is null || !command.IsRunning, 10);
        return command;
    }
}