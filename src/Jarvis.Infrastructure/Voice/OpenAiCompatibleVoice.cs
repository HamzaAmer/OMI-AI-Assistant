using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jarvis.Voice;

namespace Jarvis.Infrastructure.Voice;

/// <summary>
/// Shared failure bookkeeping: a few failures in a row degrade a provider, a rejected key makes it unavailable. Failures are classified
/// from the HTTP status and the transport, never from provider text; no provider wording is kept.
/// </summary>
internal abstract class VoiceEndpointHealth
{
    private int _failures;
    private volatile bool _accountProblem;

    // A key, permission or credit problem is reported as Degraded with its own notice, never as a permanent latch: the owner may fix
    // it on the provider website without changing the key, and the next attempt must really be made. Unavailable is reserved for
    // "no key configured", which the provider computes from its settings.
    public ComponentHealth Health => _accountProblem || _failures >= 2 ? ComponentHealth.Degraded : ComponentHealth.Ready;

    protected void Succeeded()
    {
        Interlocked.Exchange(ref _failures, 0);
        _accountProblem = false;
    }

    /// <summary>
    /// The provider's short machine code for a refusal (the "status" or "code" of its error object, for example
    /// "missing_permissions"), only if it is a plain lowercase code. The message and everything else in the body is dropped.
    /// </summary>
    internal static async Task<string?> ReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (text.Length > 8_192)
            {
                return null;
            }

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            JsonElement error = root;
            if (root.ValueKind == JsonValueKind.Object && (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object))
            {
                error = detail;
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var inner) && inner.ValueKind == JsonValueKind.Object)
            {
                error = inner;
            }

            foreach (var name in new[] { "status", "code" })
            {
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: >= 3 and <= 40 } code && code.All(c => c is >= 'a' and <= 'z' or '_'))
                {
                    return code;
                }
            }
        }
        catch (Exception failure) when (failure is JsonException or HttpRequestException or InvalidOperationException)
        {
        }

        return null;
    }

    protected Exception Failed(HttpStatusCode status, string? reason = null)
    {
        var kind = (int)status switch
        {
            401 or 403 when reason is "missing_permissions" => VoiceFailureKind.PermissionMissing,
            401 or 403 when reason is "quota_exceeded" => VoiceFailureKind.QuotaExceeded,
            401 or 403 => VoiceFailureKind.AuthenticationFailed,
            429 => VoiceFailureKind.RateLimited,
            408 or 504 => VoiceFailureKind.Timeout,
            400 or 413 or 415 or 422 => VoiceFailureKind.UnsupportedAudio,
            >= 500 => VoiceFailureKind.ProviderUnavailable,
            _ => VoiceFailureKind.InvalidResponse,
        };
        return Failed(kind, (int)status, reason);
    }

    protected Exception Failed(VoiceFailureKind kind, int? status = null, string? reason = null)
    {
        Interlocked.Increment(ref _failures);
        if (kind is VoiceFailureKind.AuthenticationFailed or VoiceFailureKind.PermissionMissing or VoiceFailureKind.QuotaExceeded or VoiceFailureKind.ConfigurationMissing)
        {
            _accountProblem = true;
        }

        return new VoiceProviderException(kind, "The speech provider failed (" + kind + (status is { } s ? " " + s : string.Empty) + ").", status, null, reason);
    }

    protected Exception Failed(Exception inner) =>
        inner switch
        {
            OperationCanceledException => Failed(VoiceFailureKind.Timeout),
            HttpRequestException => Failed(VoiceFailureKind.NetworkUnavailable),
            JsonException => Failed(VoiceFailureKind.InvalidResponse),
            _ => Failed(VoiceFailureKind.ProviderUnavailable),
        };
}

/// <summary>
/// Speech to text over an OpenAI-compatible /audio/transcriptions endpoint (Groq Whisper by default). Only the finished utterance is
/// sent, after the local VAD found speech; the audio is held in memory for the request and never written to disk.
/// </summary>
public sealed class OpenAiCompatibleSttProvider(HttpClient http, VoiceEndpoint endpoint) : ISttProvider, IFileSttProvider
{
    private readonly Tracker _health = new();

    public string Name => endpoint.Name;

    public ComponentHealth Health => endpoint.IsConfigured ? _health.Current : ComponentHealth.Unavailable;

    public async Task<SttResult> TranscribeAsync(byte[] pcm16Mono16k, SttOptions options, CancellationToken cancellationToken)
    {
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

    public async Task<SttResult> TranscribeFileAsync(byte[] wav, string fileName, string contentType, SttOptions options, CancellationToken cancellationToken)
    {
        if (!endpoint.IsConfigured)
        {
            throw new VoiceProviderException(VoiceFailureKind.ConfigurationMissing, "Speech recognition has no key configured.");
        }

        try
        {
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(wav);
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(file, "file", fileName);
            form.Add(new StringContent(endpoint.Model), "model");
            form.Add(new StringContent("json"), "response_format");
            form.Add(new StringContent("0"), "temperature");
            if (options.Language is "ar" or "en")
            {
                form.Add(new StringContent(options.Language), "language");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.BaseUrl + "/audio/transcriptions") { Content = form };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw _health.Failure(response.StatusCode, await VoiceEndpointHealth.ReasonAsync(response, cancellationToken));
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var text = document.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            _health.Success();
            return new SttResult(Normalize(text), document.RootElement.TryGetProperty("language", out var l) ? l.GetString() : null);
        }
        catch (VoiceProviderException)
        {
            throw;
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw _health.Failure(failure);
        }
    }

    /// <summary>Trims whitespace and the trailing sentence punctuation the model adds; the words are left exactly as heard.</summary>
    public static string Normalize(string text)
    {
        var trimmed = text.Replace('\u200F', ' ').Replace('\u200E', ' ').Trim();
        return System.Text.RegularExpressions.Regex.Replace(trimmed, @"\s+", " ").TrimEnd('.', '。', ' ');
    }

    private sealed class Tracker : VoiceEndpointHealth
    {
        public ComponentHealth Current => base.Health;

        public void Success() => Succeeded();

        public Exception Failure(HttpStatusCode status, string? reason = null) => Failed(status, reason);

        public Exception Failure(Exception inner) => Failed(inner);
    }
}

/// <summary>
/// Text to speech over an OpenAI-compatible /audio/speech endpoint (Groq PlayAI by default, with an Arabic model). The reply is plain
/// PCM WAVE, so playback needs no codec. Arabic and English text use their own model and voice.
/// </summary>
public sealed class OpenAiCompatibleTtsProvider(HttpClient http, VoiceProviderSettings settings) : ITtsProvider
{
    private readonly Tracker _health = new();

    public string Name => settings.Tts.Name;

    public ComponentHealth Health => settings.Tts.IsConfigured ? _health.Current : ComponentHealth.Unavailable;

    public async Task<AudioClip> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken)
    {
        if (!settings.Tts.IsConfigured)
        {
            throw new VoiceProviderException(VoiceFailureKind.ConfigurationMissing, "Speech synthesis has no key configured.");
        }

        var arabic = options.Language == "ar";
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["model"] = arabic ? settings.TtsModelArabic : settings.TtsModelEnglish,
            ["input"] = text.Length > 200 ? text[..200] : text,
            ["voice"] = options.Voice ?? (arabic ? settings.VoiceArabic : settings.VoiceEnglish),
            ["response_format"] = "wav",
            ["speed"] = Math.Clamp(options.Rate, 0.5, 2.0),
        });
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Tts.BaseUrl + "/audio/speech")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Tts.ApiKey);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw _health.Failure(response.StatusCode, await VoiceEndpointHealth.ReasonAsync(response, cancellationToken));
            }

            var clip = WavFormat.Read(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            _health.Success();
            return clip;
        }
        catch (VoiceProviderException)
        {
            throw;
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw _health.Failure(failure);
        }
    }

    private sealed class Tracker : VoiceEndpointHealth
    {
        public ComponentHealth Current => base.Health;

        public void Success() => Succeeded();

        public Exception Failure(HttpStatusCode status, string? reason = null) => Failed(status, reason);

        public Exception Failure(Exception inner) => Failed(inner);
    }
}