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
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);

    // Current Gemini models return an opaque thought signature with each function call and reject the follow-up without it. The Brain's
    // messages have no such field, so the client keeps the signatures by (generated) tool call id and puts them back when it rebuilds a request.
    // The signatures belong to this provider's own responses only. A tool call that another provider made has none here, and the
    // turn that contains it is sent to Gemini as plain text (see BuildRequest), so no foreign metadata is ever invented or crossed.
    // A Gemini model that issues no signature at all simply has none stored, and its function calls are replayed as they are.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _signatures = new(StringComparer.Ordinal);
    private const int MaxRememberedSignatures = 2000;

    /// <summary>Tool call ids this client generates. A tool call without this prefix was made by another provider.</summary>
    internal const string NativeCallPrefix = "gemini_";

    public async Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        var body = LlmRequestGuard.Build(() => BuildRequest(messages, tools, _signatures));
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

                var interpreted = Interpret(response.StatusCode, text, settings.Model, settings.ApiKey, _signatures);
                if (_signatures.Count > MaxRememberedSignatures)
                {
                    // Signatures only matter inside one command's run of tool rounds; a very old one is never needed again.
                    _signatures.Clear();
                }

                return interpreted;
            }
            catch (HttpRequestException) when (attempt == 1 && !cancellationToken.IsCancellationRequested)
            {
                // Failed before any response arrived: one retry is safe because nothing is executed by this call.
            }
            catch (HttpRequestException)
            {
                throw new LlmException("Could not reach Gemini. Check the internet connection and try again.", LlmFailureKind.Transient) { Category = LlmFailureCategory.NetworkUnavailable };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LlmException("Gemini took too long to answer. Please try again.", LlmFailureKind.Transient) { Category = LlmFailureCategory.Timeout };
            }
        }
    }

    internal static string BuildRequest(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, IReadOnlyDictionary<string, string>? signatures = null)
    {
        var system = string.Join("\n\n", messages.Where(m => m.Role == ChatRole.System && !string.IsNullOrEmpty(m.Content)).Select(m => m.Content));
        var contents = new JsonArray();
        var lastCalls = new Dictionary<string, string>(StringComparer.Ordinal);
        var foreignCalls = new Dictionary<string, string>(StringComparer.Ordinal);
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
                    var calls = message.ToolCalls ?? [];

                    // Gemini requires the signature it issued on the first function call of a turn. A turn whose tool calls came from
                    // another provider (this call may be a failover) has none, so it is described in words instead of being replayed
                    // as a Gemini function call: nothing is forged and nothing foreign is sent as Gemini metadata.
                    var native = signatures is null || calls.Count == 0 || calls.All(c => c.Id.StartsWith(NativeCallPrefix, StringComparison.Ordinal));
                    if (!native)
                    {
                        foreach (var call in calls)
                        {
                            foreignCalls[call.Id] = call.Name;
                            parts.Add(new JsonObject { ["text"] = $"(I called the tool {call.Name} with {call.ArgumentsJson})" });
                        }

                        contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
                        break;
                    }

                    foreach (var call in calls)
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
                    if (message.ToolCallId is not null && foreignCalls.TryGetValue(message.ToolCallId, out var foreignName))
                    {
                        pendingResults.Add(new JsonObject { ["text"] = $"Result of the tool {foreignName}: {message.Content}" });
                        break;
                    }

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
                throw new LlmException("Gemini rejected the API key (invalid or without access). Check GEMINI_API_KEY.", LlmFailureKind.Permanent) { Category = LlmFailureCategory.AuthenticationFailed, Detail = ((int)status).ToString() };
            case 429:
                throw new LlmException("Gemini is rate limiting requests or the free quota is used up. Wait a moment and try again.", LlmFailureKind.Transient) { Category = LlmFailureCategory.RateLimited, Detail = ((int)status).ToString() };
            case >= 500:
                throw new LlmException("Gemini had a service error. Please try again.", LlmFailureKind.Transient) { Detail = ((int)status).ToString(), Category = LlmFailureCategory.ProviderUnavailable };
            case >= 400:
                if (body.Contains("API key not valid", StringComparison.OrdinalIgnoreCase) || body.Contains("API_KEY_INVALID", StringComparison.Ordinal))
                {
                    throw new LlmException("Gemini rejected the API key (invalid or without access). Check GEMINI_API_KEY.", LlmFailureKind.Permanent) { Category = LlmFailureCategory.AuthenticationFailed, Detail = ((int)status).ToString() };
                }

                // A conversation or tool-call format problem is the adapter's, not the owner's configuration: another provider may answer.
                if (body.Contains("thought_signature", StringComparison.OrdinalIgnoreCase) || body.Contains("thoughtSignature", StringComparison.Ordinal)
                    || body.Contains("function call", StringComparison.OrdinalIgnoreCase) || body.Contains("function response", StringComparison.OrdinalIgnoreCase))
                {
                    throw new LlmException("Gemini could not continue that tool conversation.", LlmFailureKind.Protocol) { Detail = $"{(int)status}{ErrorDetail(body, apiKey)}", Category = LlmFailureCategory.RequestRejected };
                }

                throw new LlmException("Gemini rejected the request.", LlmFailureKind.Rejected)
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
            throw new LlmException("Gemini returned a response JARVIS could not read.", LlmFailureKind.Protocol);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new LlmException("Gemini returned an unexpected response.", LlmFailureKind.Protocol);
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                throw new LlmException("Gemini reported an error.", LlmFailureKind.Protocol) { Detail = ErrorDetail(body, apiKey) };
            }

            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
            {
                throw new LlmException(root.TryGetProperty("promptFeedback", out var feedback) && feedback.ValueKind == JsonValueKind.Object && feedback.TryGetProperty("blockReason", out _)
                    ? "Gemini declined to answer that request."
                    : "The model returned no usable answer.", LlmFailureKind.Protocol);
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
                        var id = $"{NativeCallPrefix}{calls.Count + 1}_{Guid.NewGuid().ToString("N")[..8]}";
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
                throw new LlmException("The model returned no usable answer.", LlmFailureKind.Protocol);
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
