using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.Llm;

/// <summary>
/// Google Gemini Developer API (generateContent with function calling) through plain HttpClient. The key travels only in the
/// x-goog-api-key header, never in a URL, message, exception or log. The Brain's messages, tools and tool results are translated to
/// Gemini's contents/functionDeclarations/functionCall/functionResponse and back into the same <see cref="LlmResponse"/> every
/// provider returns. Failures become <see cref="LlmException"/> with a message safe to show. This client only talks to the model, so
/// the one retry after a failure that happened before any response can never repeat a side effect.
/// </summary>
public sealed class GeminiLlmClient(HttpClient http, LlmSettings settings, TimeSpan? requestTimeout = null) : ILlmClient
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    // Current Gemini models return an opaque thought signature with each function call and reject the follow-up without it. The Brain's
    // messages have no such field, so the client keeps the signatures by (generated) tool call id and puts them back when it rebuilds a request.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _signatures = new(StringComparer.Ordinal);

    public async Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        var body = BuildRequest(messages, tools, _signatures);
        var url = $"{settings.BaseUrl.TrimEnd('/')}/models/{Uri.EscapeDataString(settings.Model)}:generateContent";
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(requestTimeout ?? RequestTimeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("x-goog-api-key", settings.ApiKey);
                using var response = await http.SendAsync(request, timeout.Token);
                var text = await response.Content.ReadAsStringAsync(timeout.Token);
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable && attempt == 1)
                {
                    // A demand spike: nothing was executed by this call, so one more try is safe.
                    await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
                    continue;
                }

                return Interpret(response.StatusCode, text, settings.Model, settings.ApiKey, _signatures);
            }
            catch (HttpRequestException) when (attempt == 1 && !cancellationToken.IsCancellationRequested)
            {
                // Failed before any response arrived: one retry is safe because nothing is executed by this call.
            }
            catch (HttpRequestException)
            {
                throw new LlmException("Could not reach Gemini. Check the internet connection and try again.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LlmException("Gemini took too long to answer. Please try again.");
            }
        }
    }

    internal static string BuildRequest(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, IReadOnlyDictionary<string, string>? signatures = null)
    {
        var system = string.Join("\n\n", messages.Where(m => m.Role == ChatRole.System && !string.IsNullOrEmpty(m.Content)).Select(m => m.Content));
        var contents = new JsonArray();
        var lastCalls = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonArray? pendingResults = null;

        void FlushResults()
        {
            if (pendingResults is not null)
            {
                contents.Add(new JsonObject { ["role"] = "user", ["parts"] = pendingResults });
                pendingResults = null;
            }
        }

        foreach (var message in messages)
        {
            switch (message.Role)
            {
                case ChatRole.System:
                    break;
                case ChatRole.User:
                    FlushResults();
                    contents.Add(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = message.Content ?? string.Empty }) });
                    break;
                case ChatRole.Assistant:
                    FlushResults();
                    var parts = new JsonArray();
                    if (!string.IsNullOrEmpty(message.Content))
                    {
                        parts.Add(new JsonObject { ["text"] = message.Content });
                    }

                    lastCalls.Clear();
                    foreach (var call in message.ToolCalls ?? [])
                    {
                        lastCalls[call.Id] = call.Name;
                        var callPart = new JsonObject { ["functionCall"] = new JsonObject { ["name"] = call.Name, ["args"] = ParseObject(call.ArgumentsJson) } };
                        if (signatures is not null && signatures.TryGetValue(call.Id, out var signature))
                        {
                            callPart["thoughtSignature"] = signature;
                        }

                        parts.Add(callPart);
                    }

                    if (parts.Count == 0)
                    {
                        parts.Add(new JsonObject { ["text"] = string.Empty });
                    }

                    contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
                    break;
                case ChatRole.Tool:
                    // Consecutive tool results answer one model turn and must travel together in one content.
                    pendingResults ??= [];
                    var name = message.ToolCallId is not null && lastCalls.TryGetValue(message.ToolCallId, out var known) ? known : "tool";
                    pendingResults.Add(new JsonObject { ["functionResponse"] = new JsonObject { ["name"] = name, ["response"] = ParseObject(message.Content) } });
                    break;
            }
        }

        FlushResults();

        var root = new JsonObject { ["contents"] = contents };
        if (system.Length > 0)
        {
            root["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) };
        }

        if (tools.Count > 0)
        {
            root["tools"] = new JsonArray(new JsonObject
            {
                ["functionDeclarations"] = new JsonArray([.. tools.Select(ToDeclaration)]),
            });
            root["toolConfig"] = new JsonObject { ["functionCallingConfig"] = new JsonObject { ["mode"] = "AUTO" } };
        }

        return root.ToJsonString();
    }

    private static JsonNode ToDeclaration(LlmToolDefinition tool)
    {
        var declaration = new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description };
        if (JsonNode.Parse(tool.ParametersSchemaJson) is JsonObject schema)
        {
            // Gemini accepts an OpenAPI subset: no additionalProperties, and an object without properties must be left out.
            schema.Remove("additionalProperties");
            if (schema["required"] is JsonArray { Count: 0 })
            {
                schema.Remove("required");
            }

            if (schema["properties"] is JsonObject { Count: > 0 })
            {
                declaration["parameters"] = schema;
            }
        }

        return declaration;
    }

    private static JsonNode ParseObject(string? json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var node = JsonNode.Parse(json);
                return node is JsonObject ? node : new JsonObject { ["result"] = node };
            }
            catch (JsonException)
            {
                return new JsonObject { ["result"] = json };
            }
        }

        return new JsonObject();
    }

    internal static LlmResponse Interpret(
        HttpStatusCode status, string body, string configuredModel, string apiKey, System.Collections.Concurrent.ConcurrentDictionary<string, string>? signatures = null)
    {
        switch ((int)status)
        {
            case 401:
            case 403:
                throw new LlmException("Gemini rejected the API key (invalid or without access). Check GEMINI_API_KEY.");
            case 429:
                throw new LlmException("Gemini is rate limiting requests or the free quota is used up. Wait a moment and try again.");
            case >= 500:
                throw new LlmException($"Gemini had a service error ({(int)status}). Please try again.");
            case >= 400:
                if (body.Contains("API key not valid", StringComparison.OrdinalIgnoreCase) || body.Contains("API_KEY_INVALID", StringComparison.Ordinal))
                {
                    throw new LlmException("Gemini rejected the API key (invalid or without access). Check GEMINI_API_KEY.");
                }

                throw new LlmException($"Gemini rejected the request ({(int)status}){ErrorDetail(body, apiKey)}.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new LlmException("Gemini returned a response JARVIS could not read.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new LlmException("Gemini returned an unexpected response.");
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                throw new LlmException($"Gemini reported an error{ErrorDetail(body, apiKey)}.");
            }

            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
            {
                throw new LlmException(root.TryGetProperty("promptFeedback", out var feedback) && feedback.ValueKind == JsonValueKind.Object && feedback.TryGetProperty("blockReason", out _)
                    ? "Gemini declined to answer that request."
                    : "The model returned no usable answer.");
            }

            var text = new StringBuilder();
            var calls = new List<ToolCall>();
            if (candidates[0].ValueKind == JsonValueKind.Object
                && candidates[0].TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object
                && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (part.TryGetProperty("functionCall", out var call) && call.ValueKind == JsonValueKind.Object)
                    {
                        var name = call.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? string.Empty : string.Empty;
                        var args = call.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a.GetRawText() : "{}";
                        // A malformed call is passed on as it is; the registry will reject it and tell the model.
                        var id = $"gemini_{calls.Count + 1}_{Guid.NewGuid().ToString("N")[..8]}";
                        calls.Add(new ToolCall(id, name, args));
                        if (signatures is not null && part.TryGetProperty("thoughtSignature", out var sig) && sig.ValueKind == JsonValueKind.String)
                        {
                            signatures[id] = sig.GetString()!;
                        }
                    }
                    else if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                        && !(part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True))
                    {
                        text.Append(t.GetString());
                    }
                }
            }

            var answer = text.ToString();
            if (calls.Count == 0 && string.IsNullOrWhiteSpace(answer))
            {
                throw new LlmException("The model returned no usable answer.");
            }

            var model = root.TryGetProperty("modelVersion", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : configuredModel;
            return new LlmResponse(string.IsNullOrWhiteSpace(answer) ? null : answer, calls, model);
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
