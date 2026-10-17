using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.Llm;

/// <summary>
/// Any provider speaking the OpenAI-compatible chat completions API (Groq, Cerebras, Cloudflare Workers AI) with tool calling, using plain HttpClient. The key is sent only in the
/// Authorization header and never appears in a message, exception or log. Failures become <see cref="LlmException"/> with a message
/// safe to show. This client only talks to the model, so the one retry after a failure that happened before any response (or a 503)
/// can never repeat a side effect.
/// </summary>
public class OpenAiCompatibleLlmClient(HttpClient http, LlmSettings settings, string label, string keyVariable, TimeSpan? requestTimeout = null) : ILlmClient
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);

    public static readonly TimeSpan MaxRateLimitWait = TimeSpan.FromSeconds(2);

    public async Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        var body = LlmRequestGuard.Build(() => BuildRequest(messages, tools));
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(requestTimeout ?? RequestTimeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, settings.BaseUrl.TrimEnd('/') + "/chat/completions")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
                using var response = await http.SendAsync(request, timeout.Token);
                var text = await response.Content.ReadAsStringAsync(timeout.Token);
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable && attempt == 1)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 1
                    && response.Headers.RetryAfter?.Delta is { } wait && wait > TimeSpan.Zero && wait <= MaxRateLimitWait)
                {
                    // The free tier caps tokens per minute. A short wait then one more try is safe: this call executes nothing.
                    await Task.Delay(wait + TimeSpan.FromMilliseconds(250), timeout.Token);
                    continue;
                }

                try
                {
                    return Interpret(response.StatusCode, text, settings.Model, settings.ApiKey, label, keyVariable);
                }
                catch (LlmException limited) when (limited.Category == LlmFailureCategory.RateLimited && response.Headers.RetryAfter?.Delta is { } reset)
                {
                    // The reset the provider announced lets the chain rest this provider exactly that long instead of guessing.
                    limited.RetryAfter = reset;
                    throw;
                }
            }
            catch (HttpRequestException) when (attempt == 1 && !cancellationToken.IsCancellationRequested)
            {
                // Failed before any response arrived: one retry is safe because nothing is executed by this call.
            }
            catch (HttpRequestException)
            {
                throw new LlmException($"Could not reach {label}. Check the internet connection and try again.", LlmFailureKind.Transient) { Category = LlmFailureCategory.NetworkUnavailable };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LlmException($"{label} took too long to answer. Please try again.", LlmFailureKind.Transient) { Category = LlmFailureCategory.Timeout };
            }
        }
    }

    internal string BuildRequest(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools)
    {
        var array = new JsonArray();
        foreach (var message in messages)
        {
            var node = new JsonObject { ["role"] = message.Role.ToString().ToLowerInvariant() };
            if (message.ToolCalls is { Count: > 0 })
            {
                node["content"] = message.Content;
                node["tool_calls"] = new JsonArray([.. message.ToolCalls.Select(call => (JsonNode)new JsonObject
                {
                    ["id"] = call.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.ArgumentsJson },
                })]);
            }
            else
            {
                node["content"] = message.Content ?? string.Empty;
            }

            if (message.ToolCallId is not null)
            {
                node["tool_call_id"] = message.ToolCallId;
            }

            array.Add(node);
        }

        var root = new JsonObject { ["model"] = settings.Model, ["messages"] = array };
        if (tools.Count > 0)
        {
            root["tools"] = new JsonArray([.. tools.Select(tool => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = JsonNode.Parse(tool.ParametersSchemaJson),
                },
            })]);
            root["tool_choice"] = "auto";
        }

        return root.ToJsonString();
    }

    internal static LlmResponse Interpret(HttpStatusCode status, string body, string configuredModel, string apiKey, string label = "Groq", string keyVariable = "GROQ_API_KEY")
    {
        switch ((int)status)
        {
            case 401:
            case 403:
                throw new LlmException($"{label} rejected the API key (invalid or without access). Check {keyVariable}.", LlmFailureKind.Permanent) { Category = LlmFailureCategory.AuthenticationFailed, Detail = ((int)status).ToString() };
            case 429:
                throw new LlmException($"{label} is rate limiting requests or the quota is used up. Wait a moment and try again.", LlmFailureKind.Transient) { Category = LlmFailureCategory.RateLimited, Detail = ((int)status).ToString() };
            case >= 500:
                throw new LlmException($"{label} had a service error. Please try again.", LlmFailureKind.Transient) { Detail = ((int)status).ToString(), Category = LlmFailureCategory.ProviderUnavailable };
            case >= 400:
                if (body.Contains("tool_use_failed", StringComparison.Ordinal))
                {
                    // The model produced a tool call Groq could not parse. Nothing was executed; asking again is the remedy.
                    throw new LlmException("The model produced a malformed tool call. Nothing was done; please try again.", LlmFailureKind.Protocol) { Category = LlmFailureCategory.MalformedResponse };
                }

                // The key and the service are fine; this one request was refused (a model Groq does not offer, a payload it dislikes).
                // Another provider may well answer it, so this is a fallback case, not a terminal one.
                throw new LlmException($"{label} rejected the request.", LlmFailureKind.Rejected)
                {
                    Detail = $"{(int)status}{ErrorDetail(body, apiKey)}",
                    Category = (int)status is 404 or 410 ? LlmFailureCategory.ModelUnavailable : LlmFailureCategory.RequestRejected,
                };
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new LlmException($"{label} returned a response JARVIS could not read.", LlmFailureKind.Protocol);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new LlmException($"{label} returned an unexpected response.", LlmFailureKind.Protocol);
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                throw new LlmException($"{label} reported an error.", LlmFailureKind.Protocol) { Detail = ErrorDetail(body, apiKey) };
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
                || choices[0].ValueKind != JsonValueKind.Object
                || !choices[0].TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
            {
                throw new LlmException("The model returned no usable answer.", LlmFailureKind.Protocol);
            }

            var content = message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            var calls = new List<ToolCall>();
            if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in toolCalls.EnumerateArray())
                {
                    index++;
                    var id = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(i.GetString())
                        ? i.GetString()!
                        : $"call_{index}";
                    string name = string.Empty, arguments = string.Empty;
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
                    {
                        name = function.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? string.Empty : string.Empty;
                        arguments = function.TryGetProperty("arguments", out var a)
                            ? a.ValueKind == JsonValueKind.String ? a.GetString() ?? string.Empty : a.GetRawText()
                            : string.Empty;
                    }

                    // A malformed call is passed on as it is; the registry will reject it and tell the model.
                    calls.Add(new ToolCall(id, name, arguments));
                }
            }

            if (calls.Count == 0 && string.IsNullOrWhiteSpace(content))
            {
                throw new LlmException("The model returned no usable answer.", LlmFailureKind.Protocol);
            }

            var model = root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : configuredModel;
            return new LlmResponse(content, calls, model);
        }
    }

    private static string ErrorDetail(string body, string apiKey)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String)
            {
                var raw = message.GetString()!;
                if (apiKey.Length > 0)
                {
                    raw = raw.Replace(apiKey, "(hidden)", StringComparison.Ordinal);
                }

                var text = new string(raw.Where(ch => !char.IsControl(ch)).ToArray());
                return ": " + (text.Length > 160 ? text[..160] + "..." : text);
            }
        }
        catch (JsonException)
        {
        }

        return string.Empty;
    }
}
