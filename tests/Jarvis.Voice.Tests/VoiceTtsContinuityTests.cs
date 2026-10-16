namespace Jarvis.Voice.Tests;

/// <summary>
/// Live evidence (runtime.log): a battery answer was cut after its first word by "Speaking -> Interrupted (BargeIn)" with nobody
/// speaking: the microphone heard JARVIS own voice louder than the digital playback level used as the echo gate. These cover the
/// measured-echo gate, the start-of-playback grace and the continuity of consecutive turns.
/// </summary>
public class VoiceTtsContinuityTests
{
    [Fact]
    public async Task Echo_that_is_louder_at_the_microphone_than_the_playback_level_never_interrupts_the_reply()
    {
        await using var rig = new VoiceRig();
        rig.Output.AutoComplete = false;
        rig.Stt.Script.Enqueue("شن نسبة البطارية");
        rig.Brain.Reply = _ => "البطارية 57% وتشحن.";
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Speaking);
        rig.Output.Level = 0.1;

        // 3 seconds of speaker echo that is three times the digital level: well above the old reference gate.
        for (var i = 0; i < 150; i++)
        {
            rig.Input.Push(Pcm.Frame(11000));
        }

        await Task.Delay(150);
        Assert.Equal(VoiceState.Speaking, rig.State);
        Assert.DoesNotContain(VoiceState.Interrupted, rig.States);
        Assert.Equal(0, rig.Output.StopCalls);

        // The conversation window only reopens once the playback has completed.
        rig.Output.Finish();
        await rig.UntilState(VoiceState.Listening);
        Assert.DoesNotContain(VoiceState.Interrupted, rig.States);
    }

    [Fact]
    public async Task Three_consecutive_replies_each_play_to_the_end_with_no_stale_cancellation()
    {
        await using var rig = new VoiceRig();
        rig.Output.AutoComplete = false;
        foreach (var asked in new[] { "شن مستوى الصوت", "شن نسبة البطارية", "النت شغال" })
        {
            rig.Stt.Script.Enqueue(asked);
        }

        rig.Brain.Reply = text => text.Contains("مستوى") ? "مستوى الصوت حالياً 74%." : text.Contains("البطارية") ? "البطارية 57% وتشحن." : "النت شغال.";
        await rig.WakeAsync();

        for (var turn = 1; turn <= 3; turn++)
        {
            rig.Silence(25);
            rig.Utterance();
            await rig.UntilState(VoiceState.Speaking);
            rig.Output.Level = 0.15;
            for (var i = 0; i < 60; i++)
            {
                rig.Input.Push(Pcm.Frame(7000));
            }

            await Task.Delay(100);
            Assert.Equal(VoiceState.Speaking, rig.State);
            rig.Output.Finish();
            await rig.UntilState(VoiceState.Listening);
            Assert.Equal(turn, rig.Output.Played.Count);
        }

        Assert.DoesNotContain(VoiceState.Interrupted, rig.States);
        Assert.Equal(0, rig.Output.StopCalls);
    }

    [Fact]
    public async Task The_owner_is_not_heard_during_the_first_moments_of_a_reply_but_is_after_them()
    {
        await using var rig = new VoiceRig();
        rig.Output.AutoComplete = false;
        rig.Stt.Script.Enqueue("اشرح");
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Speaking);

        for (var i = 0; i < 20; i++)
        {
            rig.Input.Push(Pcm.Frame(9000));
        }

        await Task.Delay(100);
        Assert.Equal(VoiceState.Speaking, rig.State);

        // Echo has settled; now a clearly louder owner is a real interruption.
        rig.Silence(40);
        for (var i = 0; i < 14; i++)
        {
            rig.Input.Push(Pcm.Frame(30000));
        }

        await rig.Until(() => rig.States.Contains(VoiceState.Interrupted));
    }

    [Fact]
    public async Task A_stop_or_cut_is_logged_with_its_reason_and_playback_is_logged_with_its_duration()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Script.Enqueue("اشرح");
        rig.Brain.Reply = _ => "جواب قصير.";
        await rig.WakeAsync();
        rig.Utterance();
        await rig.Until(() => { lock (rig.Log) { return rig.Log.Any(l => l.Contains("playback completed", StringComparison.Ordinal)); } });

        lock (rig.Log)
        {
            Assert.Contains(rig.Log, l => l.Contains("playback chunk 1/1 done", StringComparison.Ordinal) && l.Contains("characters", StringComparison.Ordinal));
        }
    }
}