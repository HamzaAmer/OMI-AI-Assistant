using System.Net;
using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.Llm;

namespace Jarvis.Infrastructure.Tests;

/// <summary>
/// A stand-in for the Gemini API that enforces the rule that broke in production: every function call the model made must be sent
/// back with the thought signature it was issued. Requests that break it get the real 400. Each user request has its own rounds.
/// </summary>
internal sealed class GeminiSim(Dictionary<string, string[]> rounds, int delayMs = 0, bool alwaysRejectSignature = false) : HttpMessageHandler
{
    public readonly List<string> Violations = [];
    public int Requests;
    public readonly List<string> Bodies = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        lock (Bodies) { Bodies.Add(body); Requests++; }
        if (delayMs > 0)
        {
            await Task.Delay(delayMs, cancellationToken);
        }

        if (alwaysRejectSignature)
        {
            return Bad();
        }

        using var document = JsonDocument.Parse(body);
        var contents = document.RootElement.GetProperty("contents");
        var user = "";
        var round = 0;
        foreach (var content in contents.EnumerateArray())
        {
            var role = content.GetProperty("role").GetString();
            var parts = content.GetProperty("parts");
            if (role == "user" && user.Length == 0 && parts[0].TryGetProperty("text", out var text))
            {
                user = text.GetString() ?? "";
            }

            if (role != "model")
            {
                continue;
            }

            var first = true;
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("functionCall", out _))
                {
                    var expected = $"SIG:{user}:{round}";
                    if (first && (!part.TryGetProperty("thoughtSignature", out var sig) || sig.GetString() != expected))
                    {
                        lock (Violations) { Violations.Add($"call {round} of '{user}' carried {(part.TryGetProperty("thoughtSignature", out var s2) ? s2.GetString() : "no signature")}"); }
                        return Bad();
                    }

                    first = false;
                    round++;
                }
                else if (part.TryGetProperty("text", out var t) && t.GetString()!.StartsWith("(I called", StringComparison.Ordinal))
                {
                    round++;
                }
            }
        }

        var plan = rounds.GetValueOrDefault(user) ?? [];
        string reply;
        if (round < plan.Length)
        {
            var args = plan[round] == "maximize_window" ? "{\"target\":\"Spotify\"}" : "{}";
            reply = $"{{\"candidates\":[{{\"content\":{{\"parts\":[{{\"functionCall\":{{\"name\":\"{plan[round]}\",\"args\":{args}}},\"thoughtSignature\":\"SIG:{user}:{round}\"}}]}}}}]}}";
        }
        else
        {
            reply = $"{{\"candidates\":[{{\"content\":{{\"parts\":[{{\"text\":\"final for {user}\"}}]}}}}]}}";
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) };
    }

    private static HttpResponseMessage Bad() => new(HttpStatusCode.BadRequest)
    {
        Content = new StringContent("{\"error\":{\"code\":400,\"message\":\"Function call is missing a thought_signature in functionCall parts. This is required for tools to work correctly.\",\"status\":\"INVALID_ARGUMENT\"}}"),
    };
}

public class GeminiFailoverTests
{
    private static GeminiLlmClient Gemini(GeminiSim sim)
    {
        Assert.True(LlmSettings.TryLoadSelected(n => n switch { "JARVIS_LLM_PROVIDER" => "gemini", "GEMINI_API_KEY" => "key", _ => null }, out var settings, out _));
        return new GeminiLlmClient(new HttpClient(sim), settings);
    }

    private static (DesktopRig Rig, Harness Harness, long Handle) World()
    {
        var rig = new DesktopRig();
        var window = rig.Add("Spotify Premium", "Spotify");
        return (rig, new Harness(rig.Processes, desktop: rig.Desktop), window.Handle);
    }

    [Fact]
    public async Task A_function_call_signature_is_returned_with_the_tool_result_continuation()
    {
        var sim = new GeminiSim(new() { ["check app"] = ["list_open_applications"] });
        var (_, h, _) = World();
        using var harness = h;
        var brain = new BrainService(Gemini(sim), h.Registry, new AutoGate(false));

        var reply = await brain.RespondAsync("check app");

        Assert.False(reply.Failed);
        Assert.Equal("final for check app", reply.Text);
        Assert.Equal(2, sim.Requests);
        Assert.Empty(sim.Violations);
        Assert.Contains("SIG:check app:0", sim.Bodies[1]);
    }

    [Fact]
    public async Task Several_tool_rounds_keep_each_signature_with_its_own_call()
    {
        var sim = new GeminiSim(new() { ["many app"] = ["list_open_applications", "get_active_window", "list_open_applications"] });
        var (_, h, _) = World();
        using var harness = h;
        var brain = new BrainService(Gemini(sim), h.Registry, new AutoGate(false));

        var reply = await brain.RespondAsync("many app");

        Assert.Equal("final for many app", reply.Text);
        Assert.Equal(4, sim.Requests);
        Assert.Empty(sim.Violations);
        Assert.Contains("SIG:many app:0", sim.Bodies[3]);
        Assert.Contains("SIG:many app:1", sim.Bodies[3]);
        Assert.Contains("SIG:many app:2", sim.Bodies[3]);
    }

    [Fact]
    public async Task Concurrent_commands_never_see_each_others_signatures()
    {
        var sim = new GeminiSim(new() { ["alpha app"] = ["list_open_applications", "get_active_window"], ["beta app"] = ["get_active_window", "list_open_applications"] }, delayMs: 30);
        var (_, h, _) = World();
        using var harness = h;
        var client = Gemini(sim);
        var a = new BrainService(client, h.Registry, new AutoGate(false)).RespondAsync("alpha app");
        var b = new BrainService(client, h.Registry, new AutoGate(false)).RespondAsync("beta app");

        var results = await Task.WhenAll(a, b);

        Assert.Equal(["final for alpha app", "final for beta app"], results.Select(r => r.Text));
        Assert.Empty(sim.Violations);
        Assert.All(sim.Bodies.Where(x => x.Contains("SIG:alpha app")), x => Assert.DoesNotContain("SIG:beta app", x));
        Assert.All(sim.Bodies.Where(x => x.Contains("SIG:beta app")), x => Assert.DoesNotContain("SIG:alpha app", x));
    }

    [Fact]
    public async Task A_missing_signature_error_is_a_protocol_failure_and_never_shows_raw_provider_text()
    {
        var client = Gemini(new GeminiSim([], alwaysRejectSignature: true));

        var failure = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync([new ChatMessage(ChatRole.User, "hi")], []));

        Assert.Equal(LlmFailureKind.Protocol, failure.Kind);
        Assert.DoesNotContain("400", failure.Message);
        Assert.DoesNotContain("thought_signature", failure.Message);
        Assert.Contains("thought_signature", failure.Detail);
    }

    [Fact]
    public async Task A_protocol_failure_in_gemini_falls_back_to_openrouter()
    {
        var log = new List<string>();
        var groq = FakeProvider.Fails(LlmFailureKind.Transient);
        var chain = new FailoverLlmClient(
            [new LlmProviderEntry("groq", groq), new LlmProviderEntry("gemini", Gemini(new GeminiSim([], alwaysRejectSignature: true))), new LlmProviderEntry("openrouter", FakeProvider.Says("from openrouter"))],
            rest: TimeSpan.Zero, diagnostics: d => log.Add($"{d.FailureClass}|{d.Final}|{d.Detail}"));

        var response = await chain.CompleteAsync([new ChatMessage(ChatRole.User, "hi")], []);

        Assert.Equal("from openrouter", response.Content);
        Assert.Contains(log, l => l.StartsWith("transient|openrouter|") && l.Contains("thought_signature"));
    }

    [Fact]
    public async Task A_tool_that_already_ran_runs_exactly_once_when_the_continuation_fails_over()
    {
        var (rig, h, handle) = World();
        using var harness = h;
        var groq = new FakeProvider((call, _) => call == 1
            ? Task.FromResult(new LlmResponse(null, [new ToolCall("call_1", "maximize_window", "{\"target\":\"Spotify\"}")], "t/model"))
            : throw new LlmException("rate limited", LlmFailureKind.Transient));
        var gemini = Gemini(new GeminiSim([], alwaysRejectSignature: true));
        var chain = new FailoverLlmClient(
            [new LlmProviderEntry("groq", groq), new LlmProviderEntry("gemini", gemini), new LlmProviderEntry("openrouter", FakeProvider.Says("done by openrouter"))],
            rest: TimeSpan.Zero);
        var brain = new BrainService(chain, h.Registry, new AutoGate(false));

        var reply = await brain.RespondAsync("كبر Spotify");

        Assert.Equal("done by openrouter", reply.Text);
        Assert.Single(rig.Windows.Log, l => l == $"maximize {handle}");
    }

    [Fact]
    public async Task A_tool_call_made_by_another_provider_continues_on_gemini_without_forged_metadata()
    {
        var (rig, h, handle) = World();
        using var harness = h;
        var sim = new GeminiSim([]);
        var groq = new FakeProvider((call, _) => call == 1
            ? Task.FromResult(new LlmResponse(null, [new ToolCall("call_1", "maximize_window", "{\"target\":\"Spotify\"}")], "t/model"))
            : throw new LlmException("rate limited", LlmFailureKind.Transient));
        var chain = new FailoverLlmClient([new LlmProviderEntry("groq", groq), new LlmProviderEntry("gemini", Gemini(sim))], rest: TimeSpan.Zero);
        var brain = new BrainService(chain, h.Registry, new AutoGate(false));

        var reply = await brain.RespondAsync("كبر Spotify");

        Assert.False(reply.Failed);
        Assert.Equal("final for كبر Spotify", reply.Text);
        Assert.Empty(sim.Violations);
        using var sent = JsonDocument.Parse(sim.Bodies.Single());
        var parts = sent.RootElement.GetProperty("contents").EnumerateArray().SelectMany(c => c.GetProperty("parts").EnumerateArray()).ToList();
        Assert.All(parts, p => Assert.False(p.TryGetProperty("functionCall", out _) || p.TryGetProperty("functionResponse", out _) || p.TryGetProperty("thoughtSignature", out _)));
        Assert.Contains(parts, p => p.TryGetProperty("text", out var text) && text.GetString()!.Contains("maximize_window"));
        Assert.Single(rig.Windows.Log, l => l == $"maximize {handle}");
    }

    [Fact]
    public async Task Groq_rate_limited_then_gemini_does_the_tool_call_continuation_and_answer()
    {
        var (rig, h, handle) = World();
        using var harness = h;
        var sim = new GeminiSim(new() { ["كبر Spotify"] = ["maximize_window"] });
        var chain = new FailoverLlmClient([new LlmProviderEntry("groq", FakeProvider.Fails(LlmFailureKind.Transient)), new LlmProviderEntry("gemini", Gemini(sim))], rest: TimeSpan.Zero);
        var brain = new BrainService(chain, h.Registry, new AutoGate(false));

        var reply = await brain.RespondAsync("كبر Spotify");

        Assert.Equal("final for كبر Spotify", reply.Text);
        Assert.Empty(sim.Violations);
        Assert.Single(rig.Windows.Log, l => l == $"maximize {handle}");
    }

    [Fact]
    public async Task No_raw_provider_error_reaches_telegram_when_the_chain_is_exhausted_or_a_single_provider_rejects()
    {
        var exhausted = new FailoverLlmClient(
            [new LlmProviderEntry("gemini", Gemini(new GeminiSim([], alwaysRejectSignature: true))), new LlmProviderEntry("openrouter", FakeProvider.Fails(LlmFailureKind.Transient))],
            rest: TimeSpan.Zero);
        using (var rig = new TelegramRig(exhausted))
        {
            await rig.Transport.HandleAsync(TelegramRig.Text("كبره"), default);
            var text = rig.Api.Messages[^1].Text;
            Assert.Contains(BrainService.ModelUnavailableArabic, text);
            Assert.DoesNotContain("Gemini", text);
            Assert.DoesNotContain("400", text);
            Assert.DoesNotContain("thought_signature", text);
        }

        using var single = new TelegramRig(Gemini(new GeminiSim([], alwaysRejectSignature: true)));
        await single.Transport.HandleAsync(TelegramRig.Text("كبره"), default);
        var shown = single.Api.Messages[^1].Text;
        Assert.DoesNotContain("400", shown);
        Assert.DoesNotContain("thought_signature", shown);
    }
}
