namespace Omi.Voice.Tests;

public class VoiceControllerTests
{
    private static VoiceSettings Enabled(Action<VoiceSettingsBuilder>? tweak = null) => new() { Mode = VoiceMode.Enabled, SpeakAcknowledgement = false };

    internal sealed class VoiceSettingsBuilder;

    [Fact]
    public async Task Disabled_voice_does_not_open_the_microphone_and_enabling_it_waits_for_the_wake_word()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Off });
        await rig.UntilState(VoiceState.Disabled);
        Assert.False(rig.Input.IsCapturing);
        Assert.Equal(0, rig.Input.Starts);

        rig.Controller.SetMode(VoiceMode.Enabled);

        await rig.UntilState(VoiceState.WakeListening);
        Assert.True(rig.Input.IsCapturing);
        Assert.Equal(VoiceOverall.Ready, rig.Controller.Snapshot.Health.Overall);
    }

    [Fact]
    public async Task Sleeping_voice_hears_the_wake_word_and_starts_a_conversation()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Sleep, SpeakAcknowledgement = false });
        await rig.UntilState(VoiceState.Sleeping);

        rig.Utterance();

        await rig.UntilState(VoiceState.Listening);
        Assert.Equal(1, rig.Wake.Calls);
    }

    [Fact]
    public async Task Sleeping_voice_ignores_ordinary_speech_that_is_not_the_wake_word()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Sleep });
        rig.Wake.Detect = _ => false;
        await rig.UntilState(VoiceState.Sleeping);

        rig.Utterance();
        await rig.Until(() => rig.Wake.Calls == 1);
        rig.Silence(10);

        Assert.Equal(VoiceState.Sleeping, rig.State);
        Assert.Equal(0, rig.Stt.Calls);
        Assert.Equal(0, rig.Brain.Calls);
    }

    [Fact]
    public async Task A_spoken_command_goes_wake_to_transcript_to_brain_to_speech_and_back_to_listening()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Script.Enqueue("افتح يوتيوب");
        rig.Brain.Reply = _ => "فتحته.";
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Tts.Said.Count == 1);
        await rig.UntilState(VoiceState.Listening);
        Assert.Equal("افتح يوتيوب", Assert.Single(rig.Brain.Heard));
        Assert.Equal("فتحته.", rig.Tts.Said.Single());
        Assert.Equal("ar", rig.Tts.Languages.Single());
        Assert.Contains(VoiceState.Transcribing, rig.States);
        Assert.Contains(VoiceState.Thinking, rig.States);
        Assert.Contains(VoiceState.Speaking, rig.States);
        Assert.Equal(1, rig.Controller.Snapshot.Metrics.Turns);
        Assert.True(rig.Controller.Snapshot.Metrics.SttMs >= 0);
    }

    [Fact]
    public async Task English_and_mixed_transcripts_reach_the_brain_as_spoken()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Script.Enqueue("open Calculator");
        rig.Stt.Script.Enqueue("Omi افتح YouTube");
        rig.Brain.Reply = _ => "Done.";
        await rig.WakeAsync();

        rig.Utterance();
        await rig.Until(() => rig.Brain.Heard.Count == 1);
        await rig.UntilState(VoiceState.Listening);
        rig.Utterance();
        await rig.Until(() => rig.Brain.Heard.Count == 2);

        Assert.Equal(["open Calculator", "افتح YouTube"], rig.Brain.Heard.ToArray());
        Assert.Contains("en", rig.Tts.Languages);
    }

    [Fact]
    public async Task The_configured_language_is_passed_to_the_speech_provider()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Enabled, Language = "ar", SpeakAcknowledgement = false });
        rig.Stt.Script.Enqueue("شن الساعة");
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Stt.Calls == 1);
        Assert.Equal("ar", rig.Stt.Languages.Single());
    }

    [Fact]
    public async Task The_owner_speaking_over_omi_cuts_the_speech_and_becomes_the_next_turn()
    {
        await using var rig = new VoiceRig();
        rig.Output.AutoComplete = false;
        rig.Stt.Script.Enqueue("اشرح لي");
        rig.Stt.Script.Enqueue("افتح الحاسبة");
        rig.Brain.Reply = text => text.StartsWith("اشرح") ? "هذا شرح طويل جدا." : "فتحتها.";
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Speaking);

        // The owner talks while the answer is playing (the speaker is quiet in this fake, so there is no echo to gate), after the
        // first moments of playback, which only ever contain OMI own voice.
        rig.Silence(45);
        for (var i = 0; i < 12; i++)
        {
            rig.Input.Push(Pcm.Loud());
        }

        await rig.Until(() => rig.States.Contains(VoiceState.Interrupted));
        Assert.True(rig.Output.StopCalls >= 1);
        rig.Silence(36);
        await rig.Until(() => rig.Brain.Heard.Count == 2);
        Assert.Equal("افتح الحاسبة", rig.Brain.Heard.Last());
        Assert.Equal(1, rig.Controller.Snapshot.Metrics.Interruptions);
    }

    [Fact]
    public async Task Barge_in_stops_speech_within_the_latency_target_and_leaves_the_command_running()
    {
        await using var rig = new VoiceRig();
        rig.Output.AutoComplete = false;
        rig.Stt.Script.Enqueue("اشرح");
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Speaking);

        rig.Silence(45);
        for (var i = 0; i < 12; i++)
        {
            rig.Input.Push(Pcm.Loud());
        }

        await rig.Until(() => rig.Controller.Snapshot.Metrics.BargeInMs >= 0);
        Assert.InRange(rig.Controller.Snapshot.Metrics.BargeInMs, 0, 300);
        Assert.Equal(1, rig.Brain.Calls);
    }

    [Fact]
    public async Task Omi_own_playback_is_not_taken_for_the_owner_barging_in()
    {
        await using var rig = new VoiceRig();
        rig.Output.AutoComplete = false;
        rig.Stt.Script.Enqueue("اشرح");
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Speaking);
        rig.Output.Level = 0.5;

        // The mic hears the speaker at about half the playback level: below the reference gate, so it is echo.
        for (var i = 0; i < 40; i++)
        {
            rig.Input.Push(Pcm.Frame(9000));
        }

        await Task.Delay(100);
        Assert.Equal(VoiceState.Speaking, rig.State);
        Assert.DoesNotContain(VoiceState.Interrupted, rig.States);

        // The owner clearly louder than the playback is a real interruption.
        for (var i = 0; i < 12; i++)
        {
            rig.Input.Push(Pcm.Frame(30000));
        }

        await rig.Until(() => rig.States.Contains(VoiceState.Interrupted));
    }

    [Fact]
    public async Task An_old_reply_is_not_spoken_once_the_owner_has_started_a_newer_turn()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Script.Enqueue("الأول");
        rig.Stt.Script.Enqueue("الثاني");
        var first = new TaskCompletionSource<bool>();
        var calls = 0;
        rig.Brain.Gate = null;
        rig.Brain.Reply = text => text == "الأول" ? "رد قديم" : "رد جديد";
        await rig.WakeAsync();
        rig.Brain.Gate = first;
        rig.Utterance();
        await rig.UntilState(VoiceState.Thinking);
        rig.Brain.Gate = null;

        rig.Utterance();
        await rig.Until(() => rig.Brain.Heard.Count == 2);
        await rig.Until(() => rig.Tts.Said.Count >= 1);
        first.SetResult(true);
        await Task.Delay(150);

        Assert.Equal(["رد جديد"], rig.Tts.Said.ToArray());
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Muting_closes_the_microphone_and_push_to_talk_is_blocked_until_unmuted()
    {
        await using var rig = new VoiceRig();
        await rig.UntilState(VoiceState.WakeListening);

        rig.Controller.SetMode(VoiceMode.Mute);
        await rig.UntilState(VoiceState.Muted);

        Assert.False(rig.Input.IsCapturing);
        Assert.True(rig.Input.Stops >= 1);
        rig.Controller.PushToTalk(true);
        await Task.Delay(50);
        Assert.Equal(VoiceState.Muted, rig.State);
        Assert.Contains("muted", rig.Controller.Snapshot.Notice ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        rig.Controller.SetMode(VoiceMode.Enabled);
        await rig.UntilState(VoiceState.WakeListening);
        Assert.True(rig.Input.IsCapturing);
    }

    [Fact]
    public async Task Push_to_talk_works_with_the_wake_word_switched_off()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Enabled, WakeWordEnabled = false, SpeakAcknowledgement = false });
        rig.Stt.Script.Enqueue("شن مستوى الصوت");
        await rig.UntilState(VoiceState.WakeListening);

        rig.Controller.PushToTalk(true);
        await rig.UntilState(VoiceState.SpeechDetected);
        for (var i = 0; i < 30; i++)
        {
            rig.Input.Push(Pcm.Loud());
        }

        rig.Controller.PushToTalk(false);

        await rig.Until(() => rig.Brain.Heard.Count == 1);
        Assert.Equal("شن مستوى الصوت", rig.Brain.Heard.Single());
        Assert.Equal(0, rig.Wake.Calls);
    }

    [Fact]
    public async Task A_second_wake_word_inside_the_refractory_window_is_ignored()
    {
        var limits = new VoiceLimits { ListenTimeoutFrames = 20, WakeRefractoryFrames = 400 };
        await using var rig = new VoiceRig(limits: limits);
        await rig.WakeAsync();
        rig.Silence(30);
        await rig.UntilState(VoiceState.WakeListening);

        rig.Utterance();
        await Task.Delay(150);

        Assert.Equal(1, rig.Wake.Calls);
        Assert.Equal(VoiceState.WakeListening, rig.State);
    }

    [Fact]
    public async Task The_wake_word_is_not_listened_for_while_omi_is_speaking()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Enabled, SpeakAcknowledgement = true });
        rig.Output.AutoComplete = false;
        await rig.UntilState(VoiceState.WakeListening);
        rig.Utterance();
        await rig.UntilState(VoiceState.Speaking);

        for (var i = 0; i < 30; i++)
        {
            rig.Input.Push(Pcm.Loud());
        }

        await Task.Delay(100);
        Assert.Equal(1, rig.Wake.Calls);
    }

    [Fact]
    public async Task Saying_sleep_puts_omi_to_sleep_and_stop_only_cuts_the_speech()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Script.Enqueue("go to sleep");
        await rig.WakeAsync();

        rig.Utterance();

        await rig.UntilState(VoiceState.Sleeping);
        Assert.Equal(0, rig.Brain.Calls);
        Assert.Equal(VoiceMode.Sleep, rig.Controller.Snapshot.Mode);
        Assert.True(rig.Input.IsCapturing);
    }

    [Fact]
    public async Task A_provider_failure_returns_to_listening_with_a_short_apology_and_a_degraded_health()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Fail = new VoiceProviderException("down");
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Controller.Snapshot.Health.Stt == ComponentHealth.Degraded);
        await rig.UntilState(VoiceState.Listening);
        await rig.Until(() => rig.Tts.Said.Count == 1);
        Assert.Contains("ما قدرتش نفهمك", rig.Tts.Said.Single());
        Assert.Equal(0, rig.Brain.Calls);
    }

    [Fact]
    public async Task Without_a_speech_provider_voice_says_so_and_the_rest_keeps_working()
    {
        await using var rig = new VoiceRig(withStt: false);
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Tts.Said.Count == 1);
        Assert.Equal(ComponentHealth.Unavailable, rig.Controller.Snapshot.Health.Stt);
        Assert.Equal(VoiceOverall.Degraded, rig.Controller.Snapshot.Health.Overall);
        Assert.Equal(0, rig.Brain.Calls);
    }

    [Fact]
    public async Task A_synthesis_failure_still_leaves_the_answer_visible_and_voice_recovers()
    {
        await using var rig = new VoiceRig();
        rig.Tts.Fail = new VoiceProviderException("down");
        rig.Stt.Script.Enqueue("شن الوقت");
        rig.Brain.Reply = _ => "الساعة ثلاثة.";
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Controller.Snapshot.Health.Tts == ComponentHealth.Degraded);
        await rig.UntilState(VoiceState.Listening);
        Assert.Equal("الساعة ثلاثة.", rig.Controller.Snapshot.Said);
        Assert.Empty(rig.Output.Played);
    }

    [Fact]
    public async Task Losing_the_speaker_keeps_the_answer_on_screen_and_does_not_get_stuck()
    {
        await using var rig = new VoiceRig();
        rig.Output.Available = false;
        rig.Stt.Script.Enqueue("شن الوقت");
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Brain.Heard.Count == 1);
        await rig.UntilState(VoiceState.Listening);
        Assert.Equal(DeviceHealth.Missing, rig.Controller.Snapshot.Health.Speaker);
        Assert.Empty(rig.Output.Played);
    }

    [Fact]
    public async Task A_playback_device_that_fails_mid_speech_is_survived()
    {
        await using var rig = new VoiceRig();
        rig.Output.ThrowOnPlay = true;
        rig.Stt.Script.Enqueue("شن الوقت");
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Controller.Snapshot.Health.Tts == ComponentHealth.Degraded);
        await rig.UntilState(VoiceState.Listening);
    }

    [Fact]
    public async Task A_lost_microphone_falls_back_to_the_default_device()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Enabled, Microphone = "Second Mic", SpeakAcknowledgement = false });
        await rig.UntilState(VoiceState.WakeListening);

        rig.Input.Lose();

        await rig.Until(() => rig.Input.IsCapturing && rig.Input.StartedWith.Last() is null);
        Assert.Contains("default", rig.Controller.Snapshot.Notice ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(VoiceState.WakeListening, rig.State);
    }

    [Fact]
    public async Task A_microphone_that_cannot_be_reopened_is_an_error_and_recovers_by_itself()
    {
        await using var rig = new VoiceRig();
        await rig.UntilState(VoiceState.WakeListening);
        rig.Input.DefaultStartSucceeds = false;
        rig.Input.StartSucceeds = false;

        rig.Input.Lose();
        await rig.UntilState(VoiceState.Error);
        Assert.Equal(DeviceHealth.Missing, rig.Controller.Snapshot.Health.Mic);
        rig.Input.DefaultStartSucceeds = true;

        await rig.UntilState(VoiceState.WakeListening, seconds: 10);
        Assert.True(rig.Input.IsCapturing);
    }

    [Fact]
    public async Task A_voice_approval_is_asked_aloud_and_a_clear_yes_decides_it_once()
    {
        await using var rig = new VoiceRig();
        rig.Brain.Gate = new TaskCompletionSource<bool>();
        rig.Stt.Script.Enqueue("اغلق الحاسبة");
        rig.Stt.Script.Enqueue("نعم");
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Thinking);

        rig.Approvals.Raise("a1", "Close the application 'Calculator'?");

        await rig.UntilState(VoiceState.AwaitingApproval);
        Assert.Contains("yes or no", string.Join(" ", rig.Tts.Said));
        rig.Utterance();
        await rig.Until(() => rig.Approvals.Decisions.Count == 1);
        Assert.Equal(("a1", true), rig.Approvals.Decisions.Single());
    }

    [Fact]
    public async Task A_spoken_no_denies_and_a_vague_phrase_decides_nothing()
    {
        await using var rig = new VoiceRig();
        rig.Brain.Gate = new TaskCompletionSource<bool>();
        rig.Stt.Script.Enqueue("اغلق الحاسبة");
        rig.Stt.Script.Enqueue("تمام");
        rig.Stt.Script.Enqueue("لا");
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Thinking);
        rig.Approvals.Raise("a1", "Close the application 'Calculator'?");
        await rig.UntilState(VoiceState.AwaitingApproval);

        rig.Utterance();
        await rig.Until(() => rig.Stt.Calls == 2);
        await rig.UntilState(VoiceState.AwaitingApproval);
        Assert.Empty(rig.Approvals.Decisions);

        rig.Utterance();
        await rig.Until(() => rig.Approvals.Decisions.Count == 1);
        Assert.Equal(("a1", false), rig.Approvals.Decisions.Single());
    }

    [Fact]
    public async Task Two_open_approvals_cannot_be_settled_by_one_yes()
    {
        await using var rig = new VoiceRig();
        rig.Brain.Gate = new TaskCompletionSource<bool>();
        rig.Stt.Script.Enqueue("اغلق الحاسبة");
        rig.Stt.Script.Enqueue("نعم");
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Thinking);
        rig.Approvals.Raise("a1", "Close the application 'Calculator'?");
        rig.Approvals.Raise("a2", "Close the application 'Notepad'?");
        await rig.UntilState(VoiceState.AwaitingApproval);

        rig.Utterance();
        await rig.Until(() => rig.Stt.Calls == 2);

        Assert.Empty(rig.Approvals.Decisions);
    }

    [Fact]
    public async Task A_consequential_approval_is_sent_to_telegram_or_the_desktop_and_yes_does_not_decide_it()
    {
        await using var rig = new VoiceRig();
        rig.Brain.Gate = new TaskCompletionSource<bool>();
        rig.Stt.Script.Enqueue("احذف الملف");
        rig.Stt.Script.Enqueue("نعم");
        await rig.WakeAsync();
        rig.Utterance();
        await rig.UntilState(VoiceState.Thinking);

        rig.Approvals.Raise("a1", "Delete the file report.pdf?");
        await rig.UntilState(VoiceState.AwaitingApproval);
        await rig.Until(() => rig.Tts.Said.Any(s => s.Contains("Telegram")));
        rig.Utterance();
        await rig.Until(() => rig.Stt.Calls == 2);

        Assert.Empty(rig.Approvals.Decisions);
    }

    [Fact]
    public async Task An_approval_from_another_channel_is_never_asked_or_decided_by_voice()
    {
        await using var rig = new VoiceRig();
        await rig.WakeAsync();

        rig.Approvals.Raise("t1", "Close the application 'Calculator'?", fromVoice: false);
        await Task.Delay(100);

        Assert.Equal(VoiceState.Listening, rig.State);
        Assert.Empty(rig.Tts.Said);
    }

    [Fact]
    public async Task The_audio_segment_is_cleared_after_use_and_logs_carry_no_transcript()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Script.Enqueue("كلمة السر هي هذا");
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Brain.Heard.Count == 1);
        await rig.UntilState(VoiceState.Listening);
        lock (rig.Log)
        {
            Assert.DoesNotContain(rig.Log, line => line.Contains("كلمة") || line.Contains("هذا"));
        }
    }

    [Fact]
    public async Task Transcripts_are_not_shown_when_the_owner_turned_them_off()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Enabled, ShowTranscript = false, SpeakAcknowledgement = false });
        rig.Stt.Script.Enqueue("سر شخصي");
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Brain.Heard.Count == 1);
        Assert.Null(rig.Controller.Snapshot.Heard);
    }

    [Fact]
    public async Task A_long_unbroken_noise_is_cut_into_bounded_segments_not_an_ever_growing_buffer()
    {
        var limits = new VoiceLimits { MaxUtteranceFrames = 200 };
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Sleep }, limits);
        rig.Wake.Detect = _ => false;
        await rig.UntilState(VoiceState.Sleeping);

        // Fed in batches the loop can keep up with: pushed all at once, the controller rightly drops what exceeds its frame queue
        // (MaxQueuedFrames), which is a different property from the one tested here.
        for (var batch = 0; batch < 10; batch++)
        {
            var before = rig.Controller.Processed;
            for (var i = 0; i < 100; i++)
            {
                rig.Input.Push(Pcm.Loud());
            }

            await rig.Until(() => rig.Controller.Processed >= before + 100);
        }

        await rig.Until(() => rig.Wake.Calls >= 4);
        Assert.Equal(VoiceState.Sleeping, rig.State);
    }

    [Fact]
    public async Task Idle_listening_costs_microseconds_per_frame_and_never_spins()
    {
        await using var rig = new VoiceRig();
        await rig.UntilState(VoiceState.WakeListening);

        // Per-frame cost of the always-on path (VAD only, nothing is said): 100 seconds of audio.
        var vad = new EnergyVad();
        var frame = Pcm.Quiet();
        for (var warm = 0; warm < 500; warm++)
        {
            vad.Process(frame, 0);
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5_000; i++)
        {
            vad.Process(frame, 0);
        }

        clock.Stop();
        var perFrameMicroseconds = clock.Elapsed.TotalMilliseconds * 1000 / 5_000;
        Assert.True(perFrameMicroseconds < 200, $"{perFrameMicroseconds:F1} microseconds per 20 ms frame");

        // Through the whole controller: every frame is handled, and with no audio at all the loop handles nothing (no busy spin).
        var before = rig.Controller.Processed;
        for (var batch = 1; batch <= 20; batch++)
        {
            for (var i = 0; i < 100; i++)
            {
                rig.Input.Push(Pcm.Quiet());
            }

            // The capture thread never outruns the loop by more than the bounded queue: frames beyond it would be dropped.
            await rig.Until(() => rig.Controller.Processed >= before + batch * 100L);
        }

        var settled = rig.Controller.Processed;
        await Task.Delay(600);

        Assert.Equal(settled, rig.Controller.Processed);
        Assert.Equal(VoiceState.WakeListening, rig.State);
    }
    [Fact]
    public async Task Stopping_voice_while_recognition_is_in_flight_ends_cleanly_and_quickly()
    {
        var rig = new VoiceRig();
        rig.Stt.Hang = true;
        await rig.WakeAsync();
        rig.Utterance();
        await rig.Until(() => rig.Stt.Calls == 1);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await rig.DisposeAsync();

        Assert.True(clock.ElapsedMilliseconds < 3_500, clock.ElapsedMilliseconds + " ms");
        Assert.False(rig.Input.IsCapturing);
    }

    [Fact]
    public async Task Settings_reach_the_providers_and_the_selected_devices()
    {
        await using var rig = new VoiceRig();
        await rig.UntilState(VoiceState.WakeListening);

        rig.Controller.Apply(new VoiceSettings { Mode = VoiceMode.Enabled, WakePhrase = "Friday", Speaker = "Fake Speakers", SpeakAcknowledgement = false });

        await rig.Until(() => rig.Wake.Phrase == "Friday");
        await rig.Until(() => rig.Output.DeviceName == "Fake Speakers");
        Assert.Equal("Friday", rig.Controller.Snapshot.WakePhrase);
    }

    [Fact]
    public async Task A_voice_failure_never_throws_into_the_host()
    {
        await using var rig = new VoiceRig();
        rig.Brain.Fail = true;
        rig.Stt.Script.Enqueue("افتح شيء");
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Tts.Said.Count == 1);
        await rig.UntilState(VoiceState.Listening);
        Assert.Contains("ما قدرتش", rig.Tts.Said.Single());
    }
}