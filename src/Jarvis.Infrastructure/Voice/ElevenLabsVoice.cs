using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jarvis.Voice;

namespace Jarvis.Infrastructure.Voice;

/// <summary>
/// Speech to text through ElevenLabs (POST /v1/speech-to-text). Only the finished utterance is sent, after the local VAD found speech;
/// the audio lives in memory for the request and is cleared afterwards, never written to disk. The language is a hint: "auto" lets
/// the service detect it, so Arabic (including Libyan dialect) and English are returned as spoken, never translated.
/// </summary>
public sealed class ElevenLabsSttProvider(HttpClient http, ElevenLabsSettings settings) : ISttProvider, IFileSttProvider
{
    private readonly Tracker _health = new();

    public string Name => VoiceProviderSettings.ElevenLabsName;

    public ComponentHealth Health => settings.IsConfigured ? _health.Current : ComponentHealth.Unavailable;

    public async Task<SttResult> TranscribeAsync(byte[] pcm16Mono16k, SttOptions options, CancellationToken cancellationToken)
    {
        // A cancelled turn never reaches the service: no request, no credit.
        cancellationToken.ThrowIfCancellationRequested();
        if (pcm16Mono16k.Length == 0)
        {
            // Nothing was said: no request is made and no credit is spent.
            throw new VoiceProviderException(VoiceFailureKind.UnsupportedAudio, "There was no audio to transcribe.");
        }

        var wav = WavFormat.Write(pcm16Mono16k, VoiceAudio.CaptureRate);
        try
        {
            return await TranscribeFileAsync(wav, "speech.wav", "audio/wav", options, cancellationToken);
        }
        finally
        {
            Array.Clear(wav);
        }
    }

    public async Task<SttResult> TranscribeFileAsync(byte[] audio, string fileName, string contentType, SttOptions options, CancellationToken cancellationToken)
    {
        if (!settings.IsConfigured)
        {
            throw new VoiceProviderException(VoiceFailureKind.ConfigurationMissing, "Speech recognition has no key configured.");
        }

        try
        {
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(audio);
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(file, "file", fileName);
            form.Add(new StringContent(settings.SttModel), "model_id");
            form.Add(new StringContent("false"), "tag_audio_events");
            if (options.Language is "ar" or "en")
            {
                form.Add(new StringContent(options.Language), "language_code");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, settings.BaseUrl + "/v1/speech-to-text") { Content = form };
            request.Headers.Add("xi-api-key", settings.ApiKey);
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw _health.Failure(response.StatusCode, await VoiceEndpointHealth.ReasonAsync(response, cancellationToken));
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            {
                throw _health.Failure(VoiceFailureKind.InvalidResponse);
            }

            _health.Success();
            var language = root.TryGetProperty("language_code", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
            double? confidence = root.TryGetProperty("language_probability", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
            return new SttResult(OpenAiCompatibleSttProvider.Normalize(text.GetString() ?? string.Empty), ShortLanguage(language), confidence);
        }
        catch (VoiceProviderException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw _health.Failure(VoiceFailureKind.InvalidResponse);
        }
        catch (HttpRequestException failure)
        {
            throw _health.Failure(failure);
        }
        catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
        {
            throw _health.Failure(failure);
        }
    }

    // ElevenLabs may answer with a three-letter code ("ara", "eng"); the voice runtime works with the two-letter ones.
    private static string? ShortLanguage(string? code) => code?.ToLowerInvariant() switch
    {
        "ara" or "ar" => "ar",
        "eng" or "en" => "en",
        null => null,
        var other => other,
    };

    private sealed class Tracker : VoiceEndpointHealth
    {
        public ComponentHealth Current => base.Health;

        public void Success() => Succeeded();

        public Exception Failure(HttpStatusCode status, string? reason = null) => Failed(status, reason);

        public Exception Failure(VoiceFailureKind kind, int? status = null, string? reason = null) => Failed(kind, status, reason);

        public Exception Failure(Exception inner) => Failed(inner);
    }
}

/// <summary>
/// Text to speech through ElevenLabs (POST /v1/text-to-speech/{voice_id}) as raw PCM16, so playback needs no codec. The text is sent
/// once: a failed or cancelled synthesis is never retried blindly (every call is a billed generation). The model is a multilingual
/// one, so Arabic and English text are each spoken in their own language.
/// </summary>
public sealed class ElevenLabsTtsProvider(HttpClient http, ElevenLabsSettings settings) : ITtsProvider
{
    private readonly Tracker _health = new();

    public string Name => VoiceProviderSettings.ElevenLabsName;

    public ComponentHealth Health => settings.IsConfigured ? _health.Current : ComponentHealth.Unavailable;

    public async Task<AudioClip> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken)
    {
        // Speech that was cancelled before it started is not generated (every generation is billed).
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text))
        {
            // Never synthesize silence: nothing to say is not a billed request.
            throw new VoiceProviderException(VoiceFailureKind.InvalidResponse, "There was no text to speak.");
        }

        if (!settings.IsConfigured)
        {
            throw new VoiceProviderException(VoiceFailureKind.ConfigurationMissing, "Speech synthesis has no key configured.");
        }

        var voice = Uri.EscapeDataString(string.IsNullOrWhiteSpace(options.Voice) ? settings.VoiceId : options.Voice);
        var payload = new Dictionary<string, object>
        {
            ["text"] = text.Length > 500 ? text[..500] : text,
            ["model_id"] = settings.TtsModel,
        };
        if (Math.Abs(options.Rate - 1.0) > 0.01)
        {
            payload["voice_settings"] = new Dictionary<string, object> { ["speed"] = Math.Clamp(options.Rate, 0.7, 1.2) };
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post, $"{settings.BaseUrl}/v1/text-to-speech/{voice}?output_format={settings.OutputFormat}")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("xi-api-key", settings.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("audio/*"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var reason = await VoiceEndpointHealth.ReasonAsync(response, cancellationToken);

                // A voice that does not exist (or is not allowed) is a configuration problem the owner can fix, not a provider outage.
                throw response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest
                    ? _health.Failure(VoiceFailureKind.ConfigurationMissing, (int)response.StatusCode, reason)
                    : _health.Failure(response.StatusCode, reason);
            }

            var pcm = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (pcm.Length < 2)
            {
                throw _health.Failure(VoiceFailureKind.InvalidResponse);
            }

            if (pcm.Length % 2 != 0)
            {
                pcm = pcm[..^1];
            }

            _health.Success();
            return new AudioClip(pcm, settings.SampleRate);
        }
        catch (VoiceProviderException)
        {
            throw;
        }
        catch (HttpRequestException failure)
        {
            throw _health.Failure(failure);
        }
        catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
        {
            throw _health.Failure(failure);
        }
    }

    private sealed class Tracker : VoiceEndpointHealth
    {
        public ComponentHealth Current => base.Health;

        public void Success() => Succeeded();

        public Exception Failure(HttpStatusCode status, string? reason = null) => Failed(status, reason);

        public Exception Failure(VoiceFailureKind kind, int? status = null, string? reason = null) => Failed(kind, status, reason);

        public Exception Failure(Exception inner) => Failed(inner);
    }
}
