namespace Jarvis.Voice.Tests;

public class VoiceStateMachineTests
{
    private static VoiceState Run(params VoiceTrigger[] triggers)
    {
        var machine = new VoiceStateMachine();
        foreach (var trigger in triggers)
        {
            Assert.True(machine.TryApply(trigger, out _), $"{trigger} refused in {machine.State}");
        }

        return machine.State;
    }

    [Fact]
    public void A_voice_starts_disabled_and_enabling_it_waits_for_the_wake_word()
    {
        Assert.Equal(VoiceState.Disabled, new VoiceStateMachine().State);
        Assert.Equal(VoiceState.WakeListening, Run(VoiceTrigger.Enable));
    }

    [Fact]
    public void The_whole_happy_conversation_is_one_deterministic_path()
    {
        var machine = new VoiceStateMachine();
        var path = new List<VoiceState>();
        foreach (var trigger in new[]
        {
            VoiceTrigger.Enable, VoiceTrigger.WakeDetected, VoiceTrigger.SpeechStarted, VoiceTrigger.SpeechEnded, VoiceTrigger.TranscriptReady,
            VoiceTrigger.ReplyReady, VoiceTrigger.SpeakFinished, VoiceTrigger.ListenTimeout,
        })
        {
            Assert.True(machine.TryApply(trigger, out _));
            path.Add(machine.State);
        }

        Assert.Equal(
            [
                VoiceState.WakeListening, VoiceState.Listening, VoiceState.SpeechDetected, VoiceState.Transcribing, VoiceState.Thinking,
                VoiceState.Speaking, VoiceState.Listening, VoiceState.WakeListening,
            ],
            path);
    }

    [Fact]
    public void Speaking_then_the_owner_speaks_is_interrupted_and_resumes_listening_to_the_owner()
    {
        Assert.Equal(
            VoiceState.SpeechDetected,
            Run(VoiceTrigger.Enable, VoiceTrigger.WakeDetected, VoiceTrigger.SpeakStarted, VoiceTrigger.BargeIn, VoiceTrigger.Resume));
        Assert.Equal(VoiceState.Interrupted, Run(VoiceTrigger.Enable, VoiceTrigger.WakeDetected, VoiceTrigger.SpeakStarted, VoiceTrigger.BargeIn));
    }

    [Fact]
    public void A_trigger_without_a_transition_is_refused_and_the_state_is_unchanged()
    {
        var machine = new VoiceStateMachine();

        Assert.False(machine.TryApply(VoiceTrigger.SpeechStarted, out _));
        Assert.False(machine.TryApply(VoiceTrigger.WakeDetected, out _));
        Assert.Equal(VoiceState.Disabled, machine.State);
        Assert.False(VoiceStateMachine.CanApply(VoiceState.Speaking, VoiceTrigger.WakeDetected));
    }

    [Fact]
    public void Voice_can_always_be_turned_off_muted_or_faulted_and_muting_blocks_everything_else()
    {
        foreach (var state in Enum.GetValues<VoiceState>().Where(s => s != VoiceState.Disabled))
        {
            Assert.Equal(VoiceState.Disabled, VoiceStateMachine.Next(state, VoiceTrigger.Disable));
            Assert.Equal(VoiceState.Error, VoiceStateMachine.Next(state, VoiceTrigger.Fault));
        }

        foreach (var trigger in Enum.GetValues<VoiceTrigger>().Where(t => t is not (VoiceTrigger.Unmute or VoiceTrigger.Disable or VoiceTrigger.Fault or VoiceTrigger.Mute)))
        {
            Assert.False(VoiceStateMachine.CanApply(VoiceState.Muted, trigger), "muted accepted " + trigger);
        }
    }

    [Fact]
    public void Approvals_and_failures_have_their_own_paths()
    {
        Assert.Equal(VoiceState.AwaitingApproval, Run(VoiceTrigger.Enable, VoiceTrigger.WakeDetected, VoiceTrigger.SpeechStarted, VoiceTrigger.SpeechEnded, VoiceTrigger.TranscriptReady, VoiceTrigger.ApprovalNeeded));
        Assert.Equal(VoiceState.Recovering, Run(VoiceTrigger.Enable, VoiceTrigger.Fault, VoiceTrigger.Recover));
        Assert.Equal(VoiceState.WakeListening, Run(VoiceTrigger.Enable, VoiceTrigger.Fault, VoiceTrigger.Recover, VoiceTrigger.Recovered));
    }
}

public class EnergyVadTests
{
    private static List<VadResult> Feed(EnergyVad vad, params (byte[] Frame, int Count)[] runs)
    {
        var results = new List<VadResult>();
        foreach (var (frame, count) in runs)
        {
            for (var i = 0; i < count; i++)
            {
                results.Add(vad.Process(frame, 0));
            }
        }

        return results;
    }

    [Fact]
    public void Speech_start_and_end_are_detected_with_the_pre_roll_in_the_segment()
    {
        var vad = new EnergyVad();

        var results = Feed(vad, (Pcm.Quiet(), 10), (Pcm.Loud(), 20), (Pcm.Quiet(), 40));

        Assert.Single(results, r => r.Event == VadEvent.SpeechStart);
        var end = Assert.Single(results, r => r.Event == VadEvent.SpeechEnd);
        Assert.NotNull(end.Segment);
        Assert.True(end.Segment!.Length >= 20 * VoiceAudio.FrameBytes);
        Assert.False(end.TooLong);
    }

    [Fact]
    public void The_start_needs_a_few_loud_frames_in_a_row_so_a_click_is_not_speech()
    {
        var vad = new EnergyVad();

        var results = Feed(vad, (Pcm.Quiet(), 10), (Pcm.Loud(), 2), (Pcm.Quiet(), 40));

        Assert.DoesNotContain(results, r => r.Event is VadEvent.SpeechStart or VadEvent.SpeechEnd);
    }

    [Fact]
    public void A_short_burst_is_discarded_and_silence_alone_is_never_speech()
    {
        var vad = new EnergyVad();

        var results = Feed(vad, (Pcm.Quiet(), 10), (Pcm.Loud(), 4), (Pcm.Quiet(), 40), (Pcm.Quiet(), 200));

        Assert.Contains(results, r => r.Event == VadEvent.Discarded);
        Assert.DoesNotContain(results, r => r.Event == VadEvent.SpeechEnd);
    }

    [Fact]
    public void The_silence_timeout_ends_the_utterance_after_the_configured_quiet()
    {
        var vad = new EnergyVad(new VoiceLimits { SilenceFrames = 10 });

        var results = Feed(vad, (Pcm.Quiet(), 5), (Pcm.Loud(), 20), (Pcm.Quiet(), 9));
        Assert.DoesNotContain(results, r => r.Event == VadEvent.SpeechEnd);

        Assert.Equal(VadEvent.SpeechEnd, vad.Process(Pcm.Quiet(), 0).Event);
    }

    [Fact]
    public void An_utterance_that_never_stops_is_cut_at_the_maximum_and_the_buffer_is_bounded()
    {
        var limits = new VoiceLimits { MaxUtteranceFrames = 100 };
        var vad = new EnergyVad(limits);

        var results = Feed(vad, (Pcm.Quiet(), 5), (Pcm.Loud(), 400));

        var cut = results.First(r => r.Event == VadEvent.SpeechEnd);
        Assert.True(cut.TooLong);
        Assert.True(cut.Segment!.Length <= (limits.MaxUtteranceFrames + 1) * VoiceAudio.FrameBytes);
    }

    [Fact]
    public void Steady_room_noise_raises_the_floor_instead_of_being_taken_for_speech()
    {
        var vad = new EnergyVad();
        var hum = Pcm.Frame(250);

        var results = Feed(vad, (hum, 300));
        var floor = vad.Threshold;

        Assert.DoesNotContain(results, r => r.Event == VadEvent.SpeechStart);
        Assert.True(floor >= 0.006);
        Assert.Equal(VadEvent.SpeechStart, Feed(vad, (Pcm.Loud(), 5)).First(r => r.Event != VadEvent.None).Event);
    }

    [Fact]
    public void A_playback_gate_makes_quiet_echo_not_count_as_speech()
    {
        var vad = new EnergyVad();
        var echo = Pcm.Frame(6000);

        var gated = Enumerable.Range(0, 30).Select(_ => vad.Process(echo, gate: 0.4)).ToList();
        var loud = Enumerable.Range(0, 10).Select(_ => vad.Process(Pcm.Frame(20000), gate: 0.4)).ToList();

        Assert.DoesNotContain(gated, r => r.Event == VadEvent.SpeechStart);
        Assert.Contains(loud, r => r.Event == VadEvent.SpeechStart);
    }

    [Fact]
    public void Reset_clears_everything_held_for_the_utterance()
    {
        var vad = new EnergyVad();
        Feed(vad, (Pcm.Quiet(), 5), (Pcm.Loud(), 20));

        vad.Reset();

        Assert.Equal(VadEvent.None, vad.Process(Pcm.Quiet(), 0).Event);
        Assert.DoesNotContain(Feed(vad, (Pcm.Quiet(), 40)), r => r.Event == VadEvent.SpeechEnd);
    }
}

public class VoiceLanguageTests
{
    [Theory]
    [InlineData("sleep", VoiceCommand.Sleep)]
    [InlineData("Jarvis, go to sleep.", VoiceCommand.Sleep)]
    [InlineData("go to sleep", VoiceCommand.Sleep)]
    [InlineData("جارفس نام", VoiceCommand.Sleep)]
    [InlineData("نام", VoiceCommand.Sleep)]
    [InlineData("اسكت مؤقتاً", VoiceCommand.Sleep)]
    [InlineData("اسكت", VoiceCommand.StopSpeaking)]
    [InlineData("stop", VoiceCommand.StopSpeaking)]
    [InlineData("اكتم المايك", VoiceCommand.MuteMicrophone)]
    [InlineData("mute the microphone", VoiceCommand.MuteMicrophone)]
    [InlineData("mute", VoiceCommand.None)]
    [InlineData("لا تنام", VoiceCommand.None)]
    [InlineData("I could not sleep last night", VoiceCommand.None)]
    [InlineData("open Calculator", VoiceCommand.None)]
    public void Only_whole_phrases_are_voice_commands_and_mute_alone_is_left_to_the_volume(string spoken, VoiceCommand expected)
    {
        Assert.Equal(expected, VoiceGrammar.Match(spoken));
    }

    [Theory]
    [InlineData("Jarvis افتح YouTube", "افتح YouTube")]
    [InlineData("جارفس، افتح Calculator", "افتح Calculator")]
    [InlineData("open Calculator", "open Calculator")]
    [InlineData("Jarvisfoo", "Jarvisfoo")]
    public void The_wake_name_is_removed_before_the_brain_but_the_rest_is_kept_as_spoken(string heard, string expected)
    {
        Assert.Equal(expected, VoiceGrammar.ForBrain(heard));
    }

    [Fact]
    public void A_long_list_is_summarized_and_the_details_are_left_for_the_screen()
    {
        var reply = "لقيت الملفات:\n" + string.Join("\n", Enumerable.Range(1, 50).Select(i => $"- ملف رقم {i}.txt"));

        var spoken = VoiceReplyShaper.Shape(reply);

        Assert.True(spoken.Length < 220, spoken.Length.ToString());
        Assert.Contains("50", spoken);
        Assert.Contains("الشاشة", spoken);
        Assert.DoesNotContain("ملف رقم 40", spoken);
    }

    [Fact]
    public void Markdown_and_links_are_not_read_aloud_and_a_short_answer_is_kept_whole()
    {
        var spoken = VoiceReplyShaper.Shape("**Done.** See https://example.org/a?b=1 for more.");

        Assert.DoesNotContain("*", spoken);
        Assert.DoesNotContain("https", spoken);
        Assert.StartsWith("Done.", spoken);
        Assert.Equal("تمام", VoiceReplyShaper.Shape("تمام"));
    }

    [Fact]
    public void A_long_paragraph_is_cut_at_a_sentence_and_points_to_the_screen()
    {
        var reply = string.Join(" ", Enumerable.Range(1, 30).Select(i => $"This is sentence number {i}."));

        var spoken = VoiceReplyShaper.Shape(reply, 200);

        Assert.True(spoken.Length < 260);
        Assert.EndsWith("The details are on the screen.", spoken);
    }

    [Theory]
    [InlineData("نعم", VoiceAnswer.Yes)]
    [InlineData("Yes.", VoiceAnswer.Yes)]
    [InlineData("موافق", VoiceAnswer.Yes)]
    [InlineData("لا", VoiceAnswer.No)]
    [InlineData("ارفض", VoiceAnswer.No)]
    [InlineData("تمام", VoiceAnswer.None)]
    [InlineData("ok", VoiceAnswer.None)]
    [InlineData("yes delete everything", VoiceAnswer.None)]
    [InlineData("اه ممكن", VoiceAnswer.None)]
    public void Only_an_exact_yes_or_no_answers_an_approval(string spoken, VoiceAnswer expected)
    {
        Assert.Equal(expected, VoiceApprovalRules.Interpret(spoken));
    }

    [Theory]
    [InlineData("Close the application 'Calculator'", VoiceApprovalClass.Voice)]
    [InlineData("Uninstall VideoLAN.VLC?", VoiceApprovalClass.OtherChannel)]
    [InlineData("Delete the file report.pdf", VoiceApprovalClass.OtherChannel)]
    [InlineData("Shut down this PC?", VoiceApprovalClass.OtherChannel)]
    [InlineData("Type text into a window", VoiceApprovalClass.OtherChannel)]
    [InlineData("Upload a file to the page", VoiceApprovalClass.OtherChannel)]
    [InlineData("اغلاق تطبيق الحاسبة", VoiceApprovalClass.Voice)]
    [InlineData("حذف الملف", VoiceApprovalClass.OtherChannel)]
    public void Consequential_actions_are_never_decided_by_voice(string summary, VoiceApprovalClass expected)
    {
        Assert.Equal(expected, VoiceApprovalRules.Classify(summary));
    }

    [Fact]
    public void The_approval_prompt_never_reads_private_content_aloud()
    {
        var prompt = VoiceApprovalRules.Prompt("Type password hunter2 into the field", VoiceApprovalClass.Voice);
        var other = VoiceApprovalRules.Prompt("Delete the file", VoiceApprovalClass.OtherChannel);

        Assert.DoesNotContain("hunter2", prompt);
        Assert.Contains("Telegram", other);
    }
}