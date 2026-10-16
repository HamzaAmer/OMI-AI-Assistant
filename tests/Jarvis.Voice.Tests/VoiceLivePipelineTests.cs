namespace Jarvis.Voice.Tests;

/// <summary>Regressions for the live failure: wake worked, but the command never produced a visible transcript or answer.</summary>
public class VoiceLivePipelineTests
{
    [Fact]
    public async Task The_command_spoken_right_after_the_acknowledgement_is_not_eaten_by_the_cooldown_and_reaches_stt()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Enabled, SpeakAcknowledgement = true });
        rig.Stt.Script.Enqueue("شن مستوى الصوت");
        await rig.UntilState(VoiceState.WakeListening);

        rig.Utterance();
        await rig.Until(() => rig.Tts.Said.Count >= 1);
        await rig.UntilState(VoiceState.Listening);
        rig.Utterance();

        await rig.Until(() => rig.Stt.Calls == 1);
        await rig.Until(() => rig.Brain.Heard.Count == 1);
        Assert.Equal("شن مستوى الصوت", rig.Brain.Heard.Single());
    }

    [Fact]
    public async Task The_command_spoken_while_the_acknowledgement_is_still_playing_still_gets_heard()
    {
        await using var rig = new VoiceRig(new VoiceSettings { Mode = VoiceMode.Enabled, SpeakAcknowledgement = true });
        rig.Output.AutoComplete = false;
        rig.Stt.Script.Enqueue("شن مستوى الصوت");
        await rig.UntilState(VoiceState.WakeListening);
        rig.Utterance();
        await rig.UntilState(VoiceState.Speaking);

        // The owner does not wait for the acknowledgement: they speak over it, which is an interruption that becomes the command.
        for (var i = 0; i < 12; i++)
        {
            rig.Input.Push(Pcm.Loud());
        }

        rig.Silence(36);

        await rig.Until(() => rig.Brain.Heard.Count == 1);
    }

    [Fact]
    public async Task A_speech_provider_failure_is_visible_as_a_neutral_sentence_and_logged_by_category_only()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Fail = new VoiceProviderException(VoiceFailureKind.AuthenticationFailed, "Provider said: secret detail sk-12345", 401);
        await rig.WakeAsync();

        rig.Utterance();
        await rig.Until(() => rig.Controller.Snapshot.Notice is { Length: > 0 });

        // The owner sees the provider-neutral sentence: no status, no provider wording.
        Assert.Contains("مفتاح الصوت مرفوض", rig.Controller.Snapshot.Notice);
        Assert.DoesNotContain("401", rig.Controller.Snapshot.Notice);
        Assert.DoesNotContain("secret", rig.Controller.Snapshot.Notice);
        Assert.Equal(ComponentHealth.Degraded, rig.Controller.Snapshot.Health.Stt);
        await rig.UntilState(VoiceState.Listening);
        lock (rig.Log)
        {
            Assert.Contains(rig.Log, l => l.Contains("stt failed: AuthenticationFailed 401"));
            Assert.DoesNotContain(rig.Log, l => l.Contains("secret detail") || l.Contains("sk-12345"));
        }
    }

    [Fact]
    public async Task A_key_without_the_speech_permission_is_named_precisely_and_is_not_spoken_about_aloud()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Fail = new VoiceProviderException(VoiceFailureKind.PermissionMissing, "raw body with details", 401, reason: "missing_permissions");
        await rig.WakeAsync();

        rig.Utterance();
        await rig.Until(() => rig.Controller.Snapshot.Notice is { Length: > 0 });

        var notice = rig.Controller.Snapshot.Notice!;
        Assert.Contains("Speech to Text", notice);
        Assert.DoesNotContain("raw body", notice);
        await rig.UntilState(VoiceState.Listening);
        // Speaking the failure would need the same key: nothing is said aloud and no synthesis is attempted.
        Assert.Empty(rig.Tts.Said);
        lock (rig.Log)
        {
            Assert.Contains(rig.Log, l => l.Contains("stt failed: PermissionMissing 401 missing_permissions"));
            Assert.DoesNotContain(rig.Log, l => l.Contains("raw body"));
        }
    }

    [Fact]
    public async Task The_stage_trace_names_every_step_without_the_transcript()
    {
        await using var rig = new VoiceRig();
        rig.Stt.Script.Enqueue("كلمة سرية جدا");
        rig.Brain.Reply = _ => "تمام.";
        await rig.WakeAsync();

        rig.Utterance();
        await rig.Until(() => rig.Tts.Said.Count == 1);
        await rig.UntilState(VoiceState.Listening);

        string[] log;
        lock (rig.Log)
        {
            log = [.. rig.Log];
        }

        foreach (var stage in new[] { "mic opened", "vad speech-start", "vad speech-end", "wake detected", "stt started", "stt succeeded", "command submitted", "response ready", "tts started", "playback started", "playback completed" })
        {
            Assert.True(log.Any(l => l.Contains(stage)), "missing stage: " + stage);
        }

        Assert.DoesNotContain(log, l => l.Contains("كلمة") || l.Contains("سرية") || l.Contains("تمام"));
    }

    [Fact]
    public async Task Push_to_talk_reaches_stt_without_any_wake_word_provider_at_all()
    {
        await using var rig = new VoiceRig(withWake: false);
        rig.Stt.Script.Enqueue("شن مستوى الصوت");
        await rig.UntilState(VoiceState.WakeListening);

        rig.Controller.PushToTalk(true);
        await rig.UntilState(VoiceState.SpeechDetected);
        for (var i = 0; i < 40; i++)
        {
            rig.Input.Push(Pcm.Loud());
        }

        rig.Controller.PushToTalk(false);

        await rig.Until(() => rig.Brain.Heard.Count == 1);
        Assert.Equal("شن مستوى الصوت", rig.Brain.Heard.Single());
        Assert.Equal(ComponentHealth.Unavailable, rig.Controller.Snapshot.Health.WakeWord);
    }

    [Fact]
    public async Task A_tts_failure_still_shows_what_was_said_and_the_state_recovers()
    {
        await using var rig = new VoiceRig();
        rig.Tts.Fail = new VoiceProviderException(VoiceFailureKind.RateLimited, "raw provider body", 429);
        rig.Stt.Script.Enqueue("شن الوقت");
        rig.Brain.Reply = _ => "الساعة ثلاثة.";
        await rig.WakeAsync();

        rig.Utterance();

        await rig.Until(() => rig.Controller.Snapshot.Notice is { Length: > 0 } n && n.Contains("الصوت غير متاح") && !n.Contains("429") && !n.Contains("raw provider"));
        await rig.UntilState(VoiceState.Listening);
        Assert.Equal("الساعة ثلاثة.", rig.Controller.Snapshot.Said);
    }
}