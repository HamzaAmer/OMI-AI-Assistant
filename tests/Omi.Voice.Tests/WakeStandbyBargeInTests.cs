using System.Collections.Concurrent;

namespace Omi.Voice.Tests;

/// <summary>A wake provider that "hears" a scripted text and decides with the real <see cref="WakePhrases"/> rules, with the phrases the controller gave it.</summary>
internal sealed class ScriptedWake : IWakeWordProvider
{
    public readonly ConcurrentQueue<string> Heard = new();
    public int Calls;
    private IReadOnlyList<string> _aliases = [];

    public string Name => "scripted-wake";

    public ComponentHealth Health => ComponentHealth.Ready;

    public string Phrase { get; private set; } = "Omi";

    public Task<WakeResult> DetectAsync(byte[] segment, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        var heard = Heard.TryDequeue(out var text) ? text : string.Empty;
        return Task.FromResult(new WakeResult(WakePhrases.IsWake(heard, WakePhrases.All(Phrase, _aliases)), 0.9));
    }

    public void Configure(string phrase) => Phrase = phrase;

    public void ConfigureAliases(IReadOnlyList<string> aliases) => _aliases = aliases;
}

/// <summary>A Brain port that keeps the token of every turn and can hold a turn open, so a test can see whether a turn was cancelled.</summary>
internal sealed class TrackingBrain : IVoiceBrainPort
{
    public readonly ConcurrentQueue<string> Heard = new();
    public readonly ConcurrentQueue<CancellationToken> Tokens = new();
    public readonly TaskCompletionSource<bool> Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? HoldFor;

    public async Task<VoiceTurnResult> RunTurnAsync(string text, CancellationToken cancellationToken)
    {
        Heard.Enqueue(text);
        Tokens.Enqueue(cancellationToken);
        if (HoldFor is not null && text.StartsWith(HoldFor, StringComparison.Ordinal))
        {
            await Hold.Task.WaitAsync(cancellationToken);
        }

        return new VoiceTurnResult("Done.", false, "local");
    }
}

public class WakeStandbyTests
{
    private static VoiceSettings Settings(params string[] aliases) =>
        new() { Mode = VoiceMode.Enabled, SpeakAcknowledgement = false, WakeAliases = aliases.Length == 0 ? WakePhrases.DefaultAliases : aliases };

    [Fact]
    public async Task Standby_ignores_ordinary_room_speech_it_never_reaches_speech_recognition_or_the_brain()
    {
        var wake = new ScriptedWake();
        wake.Heard.Enqueue("what a nice day, shall we go out for lunch");
        await using var rig = new VoiceRig(Settings(), wake: wake);
        await rig.UntilState(VoiceState.WakeListening);

        rig.Utterance();
        await rig.Until(() => wake.Calls == 1);
        await Task.Delay(150);

        Assert.Equal(VoiceState.WakeListening, rig.State);
        Assert.Equal(0, rig.Stt.Calls);
        Assert.Equal(0, rig.Brain.Calls);
    }

    [Theory]
    [InlineData("Hey Omi")]
    [InlineData("hey omi!")]
    [InlineData("HEY, OMI.")]
    [InlineData("Wake up")]
    [InlineData("WAKE UP.")]
    [InlineData("Wake up friend")]
    [InlineData("Wake up, friend!")]
    [InlineData("Omi")]
    public async Task A_wake_phrase_wakes_standby_into_listening_and_the_phrase_itself_is_never_a_command(string heard)
    {
        var wake = new ScriptedWake();
        wake.Heard.Enqueue(heard);
        await using var rig = new VoiceRig(Settings(), wake: wake);
        await rig.UntilState(VoiceState.WakeListening);

        rig.Utterance();
        await rig.UntilState(VoiceState.Listening);

        // The wake phrase was consumed as activation only: it was never transcribed and never became a command.
        Assert.Equal(0, rig.Stt.Calls);
        Assert.Equal(0, rig.Brain.Calls);
    }

    [Fact]
    public async Task The_command_after_the_wake_phrase_is_the_command_and_nothing_of_the_phrase_is_in_it()
    {
        var wake = new ScriptedWake();
        wake.Heard.Enqueue("Hey Omi");
        await using var rig = new VoiceRig(Settings(), wake: wake);
        rig.Stt.Script.Enqueue("what's my battery percentage");
        await rig.UntilState(VoiceState.WakeListening);
        rig.Utterance();
        await rig.UntilState(VoiceState.Listening);

        rig.Utterance();

        await rig.Until(() => rig.Brain.Heard.Count == 1);
        Assert.Equal("what's my battery percentage", rig.Brain.Heard.Single());
    }

    [Fact]
    public async Task The_wake_phrases_are_configuration_not_code_another_alias_wakes_and_a_removed_one_does_not()
    {
        var wake = new ScriptedWake();
        wake.Heard.Enqueue("Wake up");
        await using var rig = new VoiceRig(Settings("Arise"), wake: wake);
        await rig.UntilState(VoiceState.WakeListening);

        rig.Utterance();
        await rig.Until(() => wake.Calls == 1);
        await Task.Delay(150);
        Assert.Equal(VoiceState.WakeListening, rig.State);

        wake.Heard.Enqueue("Arise");
        rig.Utterance();
        await rig.UntilState(VoiceState.Listening);
    }

    [Fact]
    public async Task Voice_off_has_no_microphone_no_wake_detection_and_ignores_every_phrase()
    {
        var wake = new ScriptedWake();
        wake.Heard.Enqueue("Hey Omi");
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Off }, wake: wake);
        await rig.UntilState(VoiceState.Disabled);

        rig.Utterance();
        await Task.Delay(150);

        Assert.False(rig.Input.IsCapturing);
        Assert.Equal(0, wake.Calls);
        Assert.Equal(VoiceState.Disabled, rig.State);
    }

    [Fact]
    public async Task Turning_voice_off_from_standby_stops_wake_detection_and_turning_it_on_returns_to_standby()
    {
        var wake = new ScriptedWake();
        await using var rig = new VoiceRig(Settings(), wake: wake);
        await rig.UntilState(VoiceState.WakeListening);

        rig.Controller.SetMode(VoiceMode.Off);
        await rig.UntilState(VoiceState.Disabled);
        Assert.False(rig.Input.IsCapturing);
        wake.Heard.Enqueue("Hey Omi");
        rig.Utterance();
        await Task.Delay(150);
        Assert.Equal(0, wake.Calls);

        rig.Controller.SetMode(VoiceMode.Enabled);
        await rig.UntilState(VoiceState.WakeListening);
        Assert.True(rig.Input.IsCapturing);
    }

    [Fact]
    public async Task Clicking_the_core_from_standby_starts_listening_without_the_wake_phrase()
    {
        await using var rig = new VoiceRig(Settings(), wake: new ScriptedWake());
        await rig.UntilState(VoiceState.WakeListening);

        rig.Controller.PushToTalk(true);

        await rig.UntilState(VoiceState.SpeechDetected);
        Assert.True(rig.Controller.Snapshot.PushToTalk);
        rig.Controller.PushToTalk(false);
    }

    [Fact]
    public async Task A_wake_phrase_said_while_a_conversation_is_open_is_dropped_but_a_command_that_starts_with_the_same_words_is_kept()
    {
        await using var rig = new VoiceRig(Settings());
        rig.Stt.Script.Enqueue("Hey Omi, what's my battery percentage?");
        rig.Stt.Script.Enqueue("Wake up at seven tomorrow");
        rig.Stt.Script.Enqueue("Wake up friend");
        await rig.WakeAsync();

        rig.Utterance();
        await rig.Until(() => rig.Brain.Heard.Count == 1);
        await rig.UntilState(VoiceState.Listening);
        rig.Utterance();
        await rig.Until(() => rig.Brain.Heard.Count == 2);
        await rig.UntilState(VoiceState.Listening);
        rig.Utterance();
        await rig.Until(() => rig.Stt.Calls == 3);
        await Task.Delay(150);

        Assert.Equal(["what's my battery percentage?", "Wake up at seven tomorrow"], rig.Brain.Heard.ToArray());
    }

    [Theory]
    [InlineData("Hey Omi", true)]
    [InlineData("hey  omi.", true)]
    [InlineData("Wake up", true)]
    [InlineData("wake up friend", true)]
    [InlineData("Omi", true)]
    [InlineData("OMI!", true)]
    [InlineData("Ommy", true)]
    [InlineData("hey omi", true)]
    [InlineData("omit", false)]
    [InlineData("omission", false)]
    [InlineData("oh me", false)]
    [InlineData("hello", false)]
    [InlineData("wake me up at seven", false)]
    [InlineData("what is the weather", false)]
    [InlineData("", false)]
    public void The_wake_rules_match_whole_phrases_only_and_ignore_case_and_punctuation(string heard, bool expected) =>
        Assert.Equal(expected, WakePhrases.IsWake(heard, WakePhrases.All("Omi", WakePhrases.DefaultAliases)));

    [Fact]
    public void The_alias_list_is_bounded_deduplicated_and_cleaned()
    {
        var phrases = WakePhrases.All("Omi", ["Hey Omi", "hey  omi!", "", new string('x', 200), "ok\u0007bad", .. Enumerable.Range(0, 40).Select(i => "alias " + i)]);

        Assert.Equal("Omi", phrases[0]);
        Assert.Single(phrases, p => p.StartsWith("Hey", StringComparison.OrdinalIgnoreCase));
        Assert.True(phrases.Count <= WakePhrases.MaxPhrases);
        Assert.All(phrases, p => Assert.InRange(p.Length, 1, WakePhrases.MaxLength));
        Assert.DoesNotContain(phrases, p => p.Any(char.IsControl));
    }
}

public class BargeInSemanticsTests
{
    private static async Task BargeInAsync(VoiceRig rig)
    {
        // The owner talks while the answer plays, after the first moments of playback (which only ever hold OMI own voice).
        rig.Silence(45);
        for (var i = 0; i < 12; i++)
        {
            rig.Input.Push(Pcm.Loud());
        }

        await rig.Until(() => rig.States.Contains(VoiceState.Interrupted));
    }

    [Theory]
    [InlineData("Wait, just tell me which ones are installers.")]
    [InlineData("What's my battery percentage?")]
    public async Task A_barge_in_stops_the_speech_starts_listening_and_is_an_ordinary_new_turn_whatever_the_topic(string interruption)
    {
        await using var rig = new VoiceRig();
        rig.Output.AutoComplete = false;
        rig.Stt.Script.Enqueue("Explain the files you found.");
        rig.Stt.Script.Enqueue(interruption);
        rig.Brain.Reply = text => text.StartsWith("Explain", StringComparison.Ordinal) ? "Here is a long explanation of those files." : "Okay.";
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Speaking);

        await BargeInAsync(rig);

        // Audio stopped and the owner is being heard.
        Assert.True(rig.Output.StopCalls >= 1);
        Assert.Contains(VoiceState.SpeechDetected, rig.States);
        rig.Silence(36);
        await rig.Until(() => rig.Brain.Heard.Count == 2);

        // The interruption reached the Brain exactly as spoken, as the next owner turn: nothing was added in front of it, no marker
        // says it follows the last answer, and nothing about the earlier turn travelled with it. The Brain alone judges relevance.
        Assert.Equal(["Explain the files you found.", interruption], rig.Brain.Heard.ToArray());
        Assert.Equal(1, rig.Controller.Snapshot.Metrics.Interruptions);
    }

    [Fact]
    public async Task A_barge_in_stops_audio_only_the_running_turn_is_not_cancelled()
    {
        var brain = new TrackingBrain { HoldFor = "Organise" };
        await using var rig = new VoiceRig(brain: brain);
        rig.Output.AutoComplete = false;
        rig.Stt.Script.Enqueue("Organise my downloads folder.");
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Thinking);

        // OMI says something while the work runs (an announcement), and the owner talks over it.
        rig.Controller.Say("Working on it.");
        await rig.UntilState(VoiceState.Speaking);
        rig.Silence(10);
        for (var i = 0; i < 12; i++)
        {
            rig.Input.Push(Pcm.Loud());
        }

        await rig.Until(() => rig.States.Contains(VoiceState.Interrupted));

        Assert.True(rig.Output.StopCalls >= 1);
        Assert.False(brain.Tokens.Single().IsCancellationRequested);
        brain.Hold.SetResult(true);
        await rig.Until(() => rig.Controller.Snapshot.Metrics.Turns >= 1);
    }

    [Fact]
    public void The_voice_to_brain_port_has_no_place_to_carry_a_follow_up_flag_or_previous_context()
    {
        var method = typeof(IVoiceBrainPort).GetMethod(nameof(IVoiceBrainPort.RunTurnAsync))!;

        Assert.Equal([typeof(string), typeof(CancellationToken)], method.GetParameters().Select(p => p.ParameterType).ToArray());
    }
}
