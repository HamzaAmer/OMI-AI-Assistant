using System.Net;
using System.Text;
using Jarvis.Infrastructure.Voice;
using Jarvis.Voice;

namespace Jarvis.Infrastructure.Tests;

/// <summary>The ElevenLabs adapters against a fake HTTP handler: no network, no real key, no audio device, no credit.</summary>
public class ElevenLabsVoiceTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public readonly List<(string Method, string Url, string? Key, string? Body)> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
            {
                Requests.Add((request.Method.Method, request.RequestUri!.ToString(), request.Headers.TryGetValues("xi-api-key", out var k) ? k.First() : null, body));
            }

            return respond(request);
        }
    }

    private static ElevenLabsSettings Settings(string key = "test-key-not-real") =>
        ElevenLabsSettings.Load(n => n switch { "ELEVENLABS_API_KEY" => key.Length == 0 ? null : key, "ELEVENLABS_VOICE_ID" => "voice-123", _ => null });

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static readonly byte[] OneSecond = new byte[32_000];

    [Fact]
    public void Configuration_comes_from_the_environment_with_safe_defaults()
    {
        var empty = ElevenLabsSettings.Load(_ => null);
        var custom = ElevenLabsSettings.Load(n => n switch
        {
            "ELEVENLABS_API_KEY" => "k",
            "ELEVENLABS_VOICE_ID" => "v1",
            "ELEVENLABS_TTS_MODEL" => "eleven_multilingual_v2",
            "ELEVENLABS_STT_MODEL" => "scribe_x",
            "ELEVENLABS_TTS_FORMAT" => "pcm_16000",
            _ => null,
        });
        var badFormat = ElevenLabsSettings.Load(n => n == "ELEVENLABS_TTS_FORMAT" ? "mp3_44100_128" : null);

        Assert.False(empty.IsConfigured);
        Assert.Equal(ElevenLabsSettings.DefaultTtsModel, empty.TtsModel);
        Assert.Equal(("v1", "eleven_multilingual_v2", "scribe_x", 16_000), (custom.VoiceId, custom.TtsModel, custom.SttModel, custom.SampleRate));
        Assert.Equal(ElevenLabsSettings.DefaultOutputFormat, badFormat.OutputFormat);
    }

    [Fact]
    public async Task The_default_stt_model_is_scribe_v2_and_is_sent_as_the_model_id_multipart_field_with_the_audio_file()
    {
        Assert.Equal("scribe_v2", ElevenLabsSettings.Load(_ => null).SttModel);
        var handler = new Handler(_ => Json(HttpStatusCode.OK, "{\"language_code\":\"ara\",\"text\":\"شن نسبة البطارية\"}"));
        var stt = new ElevenLabsSttProvider(new HttpClient(handler), Settings());

        var result = await stt.TranscribeAsync(OneSecond, new SttOptions("auto"), default);

        var body = Assert.Single(handler.Requests).Body!;
        Assert.Contains("name=model_id", body);
        Assert.Contains("scribe_v2", body);
        Assert.Contains("name=file", body);
        Assert.DoesNotContain("scribe_v1", body);
        Assert.DoesNotContain("language_code", body);
        // Arabic is returned exactly as transcribed: no translation, no rewrite.
        Assert.Equal("شن نسبة البطارية", result.Text);
    }

    [Fact]
    public async Task The_stt_model_can_still_be_overridden_by_the_environment()
    {
        var settings = ElevenLabsSettings.Load(n => n switch { "ELEVENLABS_API_KEY" => "test-key-not-real", "ELEVENLABS_STT_MODEL" => "scribe_v2_future", _ => null });
        var handler = new Handler(_ => Json(HttpStatusCode.OK, "{\"language_code\":\"eng\",\"text\":\"hello\"}"));

        await new ElevenLabsSttProvider(new HttpClient(handler), settings).TranscribeAsync(OneSecond, new SttOptions("auto"), default);

        Assert.Contains("scribe_v2_future", handler.Requests[0].Body!);
    }

    [Fact]
    public async Task A_missing_or_unknown_voice_fails_as_a_configuration_problem_without_provider_text()
    {
        const string Raw = "voice_not_found RAW BODY";
        var handler = new Handler(_ => Json(HttpStatusCode.NotFound, "{\"detail\":{\"status\":\"voice_not_found\",\"message\":\"" + Raw + "\"}}"));
        var tts = new ElevenLabsTtsProvider(new HttpClient(handler), Settings());

        var failure = await Assert.ThrowsAsync<VoiceProviderException>(() => tts.SynthesizeAsync("مرحبا", new TtsOptions("ar", null, 1), default));

        Assert.Equal(VoiceFailureKind.ConfigurationMissing, failure.Kind);
        Assert.Equal(ComponentHealth.Degraded, tts.Health);
        Assert.DoesNotContain(Raw, failure.Message);
        Assert.DoesNotContain("RAW", VoiceFailureText.Owner(failure, arabic: false) + VoiceFailureText.Owner(failure, arabic: true));
    }

    [Fact]
    public async Task A_restricted_key_is_reported_as_a_missing_permission_for_each_service_and_is_never_latched()
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return Json(HttpStatusCode.Unauthorized, "{\"detail\":{\"type\":\"authentication_error\",\"status\":\"missing_permissions\",\"message\":\"The API key you used is missing the permission speech_to_text\"}}");
        });
        var stt = new ElevenLabsSttProvider(new HttpClient(handler), Settings());
        var tts = new ElevenLabsTtsProvider(new HttpClient(handler), Settings());

        var first = await Assert.ThrowsAsync<VoiceProviderException>(() => stt.TranscribeAsync(OneSecond, new SttOptions("auto"), default));
        var second = await Assert.ThrowsAsync<VoiceProviderException>(() => stt.TranscribeAsync(OneSecond, new SttOptions("auto"), default));
        var speech = await Assert.ThrowsAsync<VoiceProviderException>(() => tts.SynthesizeAsync("مرحبا", new TtsOptions("ar", null, 1), default));

        Assert.Equal((VoiceFailureKind.PermissionMissing, "missing_permissions"), (first.Kind, first.Reason));
        Assert.Equal(VoiceFailureKind.PermissionMissing, speech.Kind);
        // The next attempt really goes out (the owner may have fixed the key on the website), and the failure is not "not configured".
        Assert.Equal(3, calls);
        Assert.Equal(ComponentHealth.Degraded, stt.Health);
        Assert.Contains("Speech to Text", VoiceFailureText.Owner(second, arabic: false, stage: "stt"));
        Assert.Contains("Text to Speech", VoiceFailureText.Owner(speech, arabic: false, stage: "tts"));
        Assert.DoesNotContain("speech_to_text", VoiceFailureText.Owner(first, arabic: false, stage: "stt"));
        Assert.True(VoiceFailureText.IsAccountProblem(first));
        Assert.Contains("missing_permissions", VoiceFailureText.Log(first));
    }

    [Fact]
    public async Task A_success_after_a_refusal_clears_the_problem_and_a_free_text_reason_is_never_kept()
    {
        var ok = false;
        var handler = new Handler(_ => ok
            ? Json(HttpStatusCode.OK, "{\"text\":\"hello\",\"language_code\":\"eng\"}")
            : Json(HttpStatusCode.Unauthorized, "{\"detail\":{\"status\":\"Invalid API key: SECRET 123\"}}"));
        var stt = new ElevenLabsSttProvider(new HttpClient(handler), Settings());

        var failure = await Assert.ThrowsAsync<VoiceProviderException>(() => stt.TranscribeAsync(OneSecond, new SttOptions("auto"), default));
        ok = true;
        await stt.TranscribeAsync(OneSecond, new SttOptions("auto"), default);

        Assert.Equal(VoiceFailureKind.AuthenticationFailed, failure.Kind);
        Assert.Null(failure.Reason);
        Assert.Equal(ComponentHealth.Ready, stt.Health);
    }

    [Fact]
    public void The_effective_voice_configuration_can_be_described_without_the_key()
    {
        var defaults = new ConfiguredTtsProvider(() => VoiceProviderSettings.Load(n => n == "ELEVENLABS_API_KEY" ? "test-key-not-real" : null), new HttpClient()).Describe();
        var chosen = new ConfiguredTtsProvider(
            () => VoiceProviderSettings.Load(n => n switch { "ELEVENLABS_API_KEY" => "test-key-not-real", "ELEVENLABS_VOICE_ID" => "voice-123", _ => null }),
            new HttpClient()).Describe();

        Assert.Contains("eleven_flash_v2_5", defaults);
        Assert.Contains("pcm_24000", defaults);
        Assert.Contains("built-in default", defaults);
        Assert.Contains("voice configured", chosen);
        Assert.DoesNotContain("test-key-not-real", defaults + chosen);
        Assert.DoesNotContain("voice-123", chosen);
    }

    [Fact]
    public void The_provider_is_chosen_by_configuration_and_defaults_to_elevenlabs()
    {
        Assert.Equal("elevenlabs", VoiceProviderSettings.Load(_ => null).SttProvider);
        var local = VoiceProviderSettings.Load(n => n == "JARVIS_VOICE_STT_PROVIDER" ? "local" : null);
        Assert.Equal(("openai-compatible", "elevenlabs"), (local.SttProvider, local.TtsProvider));
    }

    [Fact]
    public async Task Stt_sends_wav_with_the_key_in_a_header_and_returns_the_arabic_transcript_untranslated()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.OK, "{\"language_code\":\"ara\",\"language_probability\":0.98,\"text\":\"نقص ضي الشاشة 15%.\"}"));
        var stt = new ElevenLabsSttProvider(new HttpClient(handler), Settings());

        var result = await stt.TranscribeAsync(OneSecond, new SttOptions("auto"), default);

        Assert.Equal("نقص ضي الشاشة 15%", result.Text);
        Assert.Equal("ar", result.Language);
        var request = Assert.Single(handler.Requests);
        Assert.EndsWith("/v1/speech-to-text", request.Url);
        Assert.Equal("test-key-not-real", request.Key);
        Assert.DoesNotContain("test-key-not-real", request.Url);
        Assert.DoesNotContain("language_code", request.Body!);
    }

    [Fact]
    public async Task Stt_passes_a_language_hint_only_when_the_owner_chose_one_and_keeps_english_as_english()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.OK, "{\"language_code\":\"eng\",\"text\":\"open Calculator\"}"));
        var stt = new ElevenLabsSttProvider(new HttpClient(handler), Settings());

        var result = await stt.TranscribeAsync(OneSecond, new SttOptions("en"), default);

        Assert.Equal(("open Calculator", "en"), (result.Text, result.Language));
        Assert.Contains("language_code", handler.Requests[0].Body!);
    }

    [Fact]
    public async Task An_ogg_opus_voice_note_is_sent_as_it_is_with_its_own_content_type_and_no_transcoding()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.OK, "{\"language_code\":\"ara\",\"text\":\"شن نسبة البطارية\"}"));
        var stt = new ElevenLabsSttProvider(new HttpClient(handler), Settings());
        var ogg = Encoding.ASCII.GetBytes("OggS").Concat(new byte[200]).ToArray();

        var result = await stt.TranscribeFileAsync(ogg, "voice.ogg", "audio/ogg", new SttOptions("auto"), default);

        Assert.Equal("شن نسبة البطارية", result.Text);
        var body = Assert.Single(handler.Requests).Body!;
        Assert.Contains("filename=voice.ogg", body);
        Assert.Contains("audio/ogg", body);
        Assert.Contains("scribe_v2", body);
    }

    [Fact]
    public async Task Empty_audio_silence_and_a_missing_key_make_no_request_and_cost_nothing()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.OK, "{}"));

        var empty = await Assert.ThrowsAsync<VoiceProviderException>(() =>
            new ElevenLabsSttProvider(new HttpClient(handler), Settings()).TranscribeAsync([], new SttOptions("auto"), default));
        var noKey = await Assert.ThrowsAsync<VoiceProviderException>(() =>
            new ElevenLabsSttProvider(new HttpClient(handler), Settings(string.Empty)).TranscribeAsync(OneSecond, new SttOptions("auto"), default));
        var tts = await Assert.ThrowsAsync<VoiceProviderException>(() =>
            new ElevenLabsTtsProvider(new HttpClient(handler), Settings(string.Empty)).SynthesizeAsync("مرحبا", new TtsOptions("ar", null, 1), default));
        var silence = await Assert.ThrowsAsync<VoiceProviderException>(() =>
            new ElevenLabsTtsProvider(new HttpClient(handler), Settings()).SynthesizeAsync("   ", new TtsOptions("ar", null, 1), default));

        Assert.Equal(VoiceFailureKind.UnsupportedAudio, empty.Kind);
        Assert.Equal(VoiceFailureKind.ConfigurationMissing, noKey.Kind);
        Assert.Equal(VoiceFailureKind.ConfigurationMissing, tts.Kind);
        Assert.Equal(VoiceFailureKind.InvalidResponse, silence.Kind);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(401, VoiceFailureKind.AuthenticationFailed)]
    [InlineData(403, VoiceFailureKind.AuthenticationFailed)]
    [InlineData(429, VoiceFailureKind.RateLimited)]
    [InlineData(500, VoiceFailureKind.ProviderUnavailable)]
    [InlineData(503, VoiceFailureKind.ProviderUnavailable)]
    [InlineData(422, VoiceFailureKind.UnsupportedAudio)]
    public async Task Http_failures_are_classified_by_status_and_carry_no_provider_text(int status, VoiceFailureKind kind)
    {
        const string Secret = "SECRET PROVIDER BODY";
        var handler = new Handler(_ => Json((HttpStatusCode)status, "{\"detail\":{\"message\":\"" + Secret + "\"}}"));

        var stt = await Assert.ThrowsAsync<VoiceProviderException>(() =>
            new ElevenLabsSttProvider(new HttpClient(handler), Settings()).TranscribeAsync(OneSecond, new SttOptions("auto"), default));
        var tts = await Assert.ThrowsAsync<VoiceProviderException>(() =>
            new ElevenLabsTtsProvider(new HttpClient(handler), Settings()).SynthesizeAsync("مرحبا", new TtsOptions("ar", null, 1), default));

        Assert.Equal((kind, status), (stt.Kind, stt.Status));
        // For synthesis, a rejected request means the voice or its settings are wrong: a configuration problem.
        Assert.Equal(status == 422 ? VoiceFailureKind.ConfigurationMissing : kind, tts.Kind);
        Assert.DoesNotContain(Secret, stt.Message + tts.Message);
        Assert.DoesNotContain("test-key-not-real", stt.Message + tts.Message);
        Assert.DoesNotContain(Secret, VoiceFailureText.Owner(stt, arabic: true) + VoiceFailureText.Owner(stt, arabic: false));
    }

    [Fact]
    public async Task Tts_requests_raw_pcm_for_the_configured_voice_and_returns_a_playable_clip()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4_800]) });
        var tts = new ElevenLabsTtsProvider(new HttpClient(handler), Settings());

        var clip = await tts.SynthesizeAsync("تم، الصوت الآن 55%", new TtsOptions("ar", null, 1.0), default);

        Assert.Equal((24_000, 1, 4_800), (clip.SampleRate, clip.Channels, clip.Pcm.Length));
        var request = Assert.Single(handler.Requests);
        Assert.Contains("/v1/text-to-speech/voice-123?output_format=pcm_24000", request.Url);
        Assert.Equal("test-key-not-real", request.Key);
        Assert.Contains("eleven_flash_v2_5", request.Body!);
    }

    [Fact]
    public async Task A_network_failure_is_classified_and_cancellation_is_not_retried()
    {
        using var cancel = new CancellationTokenSource();
        var broken = new Handler(_ => throw new HttpRequestException("socket reset"));
        var tts = new ElevenLabsTtsProvider(new HttpClient(broken), Settings());

        var network = await Assert.ThrowsAsync<VoiceProviderException>(() => tts.SynthesizeAsync("مرحبا", new TtsOptions("ar", null, 1), default));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tts.SynthesizeAsync("مرحبا", new TtsOptions("ar", null, 1), cancel.Token));

        Assert.Equal(VoiceFailureKind.NetworkUnavailable, network.Kind);
        Assert.Single(broken.Requests);
    }

    [Fact]
    public async Task The_configured_provider_picks_up_a_key_set_later_and_reports_health_without_a_restart()
    {
        var key = string.Empty;
        var handler = new Handler(_ => Json(HttpStatusCode.OK, "{\"text\":\"hello\",\"language_code\":\"eng\"}"));
        var stt = new ConfiguredSttProvider(() => VoiceProviderSettings.Load(n => n == "ELEVENLABS_API_KEY" && key.Length > 0 ? key : null), new HttpClient(handler));

        Assert.Equal(ComponentHealth.Unavailable, stt.Health);
        key = "test-key-not-real";
        Assert.Equal(ComponentHealth.Ready, stt.Health);
        Assert.Equal("hello", (await stt.TranscribeAsync(OneSecond, new SttOptions("auto"), default)).Text);
        Assert.DoesNotContain("test-key-not-real", stt.Describe());
    }
}
