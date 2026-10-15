using Jarvis.Brain;

namespace Jarvis.Brain.Tests;

public class BrainTests
{
    private sealed class FakeLlm(params Func<IReadOnlyList<ChatMessage>, LlmResponse>[] script) : ILlmClient
    {
        private int _next;
        public readonly List<IReadOnlyList<ChatMessage>> Seen = [];
        public IReadOnlyList<LlmToolDefinition>? Tools;

        public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
        {
            Seen.Add(messages);
            Tools = tools;
            var step = script[Math.Min(_next++, script.Length - 1)];
            return Task.FromResult(step(messages));
        }
    }

    private sealed class FakeGate(Func<ApprovalRequest, bool> decide) : IApprovalGate
    {
        public readonly List<ApprovalRequest> Requests = [];

        public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, decide(request)));
        }
    }

    private sealed class Counters
    {
        public int ReadRuns;
        public readonly List<string> Acted = [];
        public int PrecheckedActs;
    }

    private static ToolRegistry Registry(Counters c, Func<ToolArguments, ToolResult?>? precheck = null) => new(
    [
        new ToolDefinition("read_tool", "Reads.", [], ToolSafety.ReadOnlySafe,
            (_, _) => { c.ReadRuns++; return Task.FromResult(ToolResult.Ok(new { value = 42 })); }, _ => "read"),
        new ToolDefinition("act_tool", "Acts.", [new ToolParameter("target", "Target.", ToolParameterKind.String, true, 16)], ToolSafety.ReversibleAction,
            (a, _) => { c.Acted.Add(a.GetString("target")!); return Task.FromResult(ToolResult.Ok(new { done = true })); },
            a => $"act on {a.GetString("target")}",
            precheck is null ? null : (a, _) => { c.PrecheckedActs++; return Task.FromResult(precheck(a)); }),
        new ToolDefinition("number_tool", "Number.", [new ToolParameter("n", "N.", ToolParameterKind.Integer, false, Min: 1, Max: 5)], ToolSafety.ReadOnlySafe,
            (a, _) => Task.FromResult(ToolResult.Ok(new { n = a.GetInt("n") })), _ => "number"),
        new ToolDefinition("big_tool", "Big.", [], ToolSafety.ReadOnlySafe,
            (_, _) => Task.FromResult(ToolResult.Ok(new { text = new string('x', 50_000) })), _ => "big"),
        new ToolDefinition("broken_tool", "Broken.", [], ToolSafety.ReadOnlySafe,
            (_, _) => throw new InvalidOperationException("secret internal detail"), _ => "broken"),
    ]);

    private static LlmResponse Say(string text) => new(text, [], "fake/model");

    private static LlmResponse Call(string id, string name, string args = "{}") => new(null, [new ToolCall(id, name, args)], "fake/model");

    private static string LastToolContent(IReadOnlyList<ChatMessage> messages) => messages.Last(m => m.Role == ChatRole.Tool).Content!;

    [Fact]
    public async Task A_plain_question_is_answered_without_any_tool()
    {
        var c = new Counters();
        var llm = new FakeLlm(_ => Say("RAM is memory."));
        var brain = new BrainService(llm, Registry(c), new FakeGate(_ => true));
        var reply = await brain.RespondAsync("What is RAM?");
        Assert.Equal("RAM is memory.", reply.Text);
        Assert.False(reply.Failed || reply.Halted);
        Assert.Equal(0, reply.ToolCallsHandled);
        Assert.Equal(0, c.ReadRuns);
        Assert.Equal("fake/model", reply.Model);
        Assert.Single(llm.Seen);
    }

    [Fact]
    public async Task The_model_is_given_the_system_prompt_and_the_tool_definitions_but_no_safety_class()
    {
        var c = new Counters();
        var llm = new FakeLlm(_ => Say("ok"));
        await new BrainService(llm, Registry(c), new FakeGate(_ => true)).RespondAsync("hi");
        Assert.Equal(ChatRole.System, llm.Seen[0][0].Role);
        Assert.Contains("JARVIS", llm.Seen[0][0].Content);
        Assert.Equal(5, llm.Tools!.Count);
        Assert.All(llm.Tools, t => Assert.DoesNotContain("safety", t.ParametersSchemaJson + t.Description, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(LlmToolDefinition).GetProperties(), p => p.Name.Contains("Safety"));
        Assert.DoesNotContain(typeof(ToolCall).GetProperties(), p => p.Name.Contains("Safety") || p.Name.Contains("Approv"));
    }

    [Fact]
    public async Task A_safe_tool_runs_automatically_and_its_result_goes_back_to_the_model()
    {
        var c = new Counters();
        var llm = new FakeLlm(_ => Call("1", "read_tool"), m => Say($"result was {LastToolContent(m)}"));
        var gate = new FakeGate(_ => true);
        var reply = await new BrainService(llm, Registry(c), gate).RespondAsync("status?");
        Assert.Equal(1, c.ReadRuns);
        Assert.Empty(gate.Requests);
        Assert.Contains("42", reply.Text);
        Assert.Equal(1, reply.ToolCallsHandled);
    }

    [Fact]
    public async Task A_reversible_tool_needs_approval_and_an_approved_action_runs_exactly_once()
    {
        var c = new Counters();
        var llm = new FakeLlm(_ => Call("1", "act_tool", "{\"target\":\"notepad\"}"), _ => Say("done"));
        var gate = new FakeGate(_ => true);
        await new BrainService(llm, Registry(c), gate).RespondAsync("do it");
        var request = Assert.Single(gate.Requests);
        Assert.Equal("act_tool", request.ToolName);
        Assert.Contains("notepad", request.ArgumentsDisplay);
        Assert.Equal(["notepad"], c.Acted);
    }

    [Fact]
    public async Task A_denied_action_never_executes_and_the_model_is_told()
    {
        var c = new Counters();
        var llm = new FakeLlm(_ => Call("1", "act_tool", "{\"target\":\"notepad\"}"), m => Say(LastToolContent(m)));
        var reply = await new BrainService(llm, Registry(c), new FakeGate(_ => false)).RespondAsync("do it");
        Assert.Empty(c.Acted);
        Assert.Contains("denied", reply.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Changed_arguments_need_a_new_approval_and_approval_is_not_reused()
    {
        var c = new Counters();
        var llm = new FakeLlm(
            _ => Call("1", "act_tool", "{\"target\":\"a\"}"),
            _ => Call("2", "act_tool", "{\"target\":\"b\"}"),
            _ => Call("3", "act_tool", "{\"target\":\"a\"}"),
            _ => Say("end"));
        var gate = new FakeGate(r => r.ArgumentsDisplay.Contains("= a"));
        await new BrainService(llm, Registry(c), gate).RespondAsync("go");
        Assert.Equal(3, gate.Requests.Count);
        Assert.Equal(["a", "a"], c.Acted);
        Assert.Equal(gate.Requests[0].Fingerprint, gate.Requests[2].Fingerprint);
        Assert.NotEqual(gate.Requests[0].Fingerprint, gate.Requests[1].Fingerprint);
    }

    private sealed class ReplayGate : IApprovalGate
    {
        private ApprovalDecision? _first;

        public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            // A gate that wrongly replays its first answer for later requests.
            _first ??= new ApprovalDecision(request.CallId, request.Fingerprint, true);
            return Task.FromResult(_first);
        }
    }

    [Fact]
    public async Task An_approval_that_does_not_match_the_exact_pending_call_is_not_honoured()
    {
        var c = new Counters();
        var llm = new FakeLlm(_ => Call("1", "act_tool", "{\"target\":\"a\"}"), _ => Call("2", "act_tool", "{\"target\":\"b\"}"), _ => Say("end"));
        await new BrainService(llm, Registry(c), new ReplayGate()).RespondAsync("go");
        Assert.Equal(["a"], c.Acted);
    }

    [Fact]
    public async Task The_model_cannot_invent_approval_by_adding_arguments()
    {
        var c = new Counters();
        var gate = new FakeGate(_ => false);
        var llm = new FakeLlm(_ => Call("1", "act_tool", "{\"target\":\"x\",\"approved\":true}"), m => Say(LastToolContent(m)));
        var reply = await new BrainService(llm, Registry(c), gate).RespondAsync("go");
        Assert.Empty(c.Acted);
        Assert.Empty(gate.Requests);
        Assert.Contains("Unexpected argument", reply.Text);
    }

    [Theory]
    [InlineData("nope_tool", "{}", "Unknown tool")]
    [InlineData("", "{}", "Unknown tool")]
    [InlineData("act_tool", "{not json", "not valid JSON")]
    [InlineData("act_tool", "[]", "must be a JSON object")]
    [InlineData("act_tool", "{}", "Missing required argument")]
    [InlineData("act_tool", "{\"target\":5}", "wrong type")]
    [InlineData("act_tool", "{\"target\":\"aaaaaaaaaaaaaaaaaaaaaaaaa\"}", "longer than")]
    [InlineData("act_tool", "{\"target\":\"a\\u0000b\"}", "control characters")]
    [InlineData("number_tool", "{\"n\":9}", "between")]
    [InlineData("number_tool", "{\"n\":\"3\"}", "wrong type")]
    [InlineData("number_tool", "{\"n\":1.5}", "wrong type")]
    [InlineData("read_tool", "{\"cmd\":\"calc\"}", "Unexpected argument")]
    public async Task Hallucinated_or_malformed_calls_are_rejected_with_a_tool_error_and_nothing_runs(string tool, string args, string expectedError)
    {
        var c = new Counters();
        var gate = new FakeGate(_ => true);
        var llm = new FakeLlm(_ => Call("1", tool, args), m => Say(LastToolContent(m)));
        var reply = await new BrainService(llm, Registry(c), gate).RespondAsync("go");
        Assert.Contains(expectedError, reply.Text);
        Assert.Empty(c.Acted);
        Assert.Equal(0, c.ReadRuns);
        Assert.Empty(gate.Requests);
    }

    [Fact]
    public async Task The_tool_loop_is_bounded_and_stops_cleanly()
    {
        var c = new Counters();
        var llm = new FakeLlm(_ => Call(Guid.NewGuid().ToString("N"), "read_tool"));
        var brain = new BrainService(llm, Registry(c), new FakeGate(_ => true), maxToolSteps: 3);
        var reply = await brain.RespondAsync("loop forever");
        Assert.True(reply.Halted);
        Assert.False(reply.Failed);
        Assert.Equal(3, c.ReadRuns);
        Assert.Contains("halted", reply.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, llm.Seen.Count);
    }

    [Fact]
    public async Task Every_tool_call_in_a_batch_gets_a_result_even_when_the_limit_is_hit()
    {
        var c = new Counters();
        var many = new LlmResponse(null, [new ToolCall("1", "read_tool", "{}"), new ToolCall("2", "read_tool", "{}"), new ToolCall("3", "read_tool", "{}")], null);
        var brain = new BrainService(new FakeLlm(_ => many), Registry(c), new FakeGate(_ => true), maxToolSteps: 2);
        var reply = await brain.RespondAsync("x");
        Assert.True(reply.Halted);
        Assert.Equal(2, c.ReadRuns);
        Assert.Equal(3, brain.History.Count(m => m.Role == ChatRole.Tool));
    }

    [Fact]
    public async Task A_model_failure_is_reported_without_crashing_and_the_conversation_stays_consistent()
    {
        var c = new Counters();
        var calls = 0;
        var llm = new FakeLlm(_ => calls++ == 0 ? throw new LlmException("rate limited") : Say("back"));
        var brain = new BrainService(llm, Registry(c), new FakeGate(_ => true));
        var before = brain.History.Count;
        var failed = await brain.RespondAsync("first");
        Assert.True(failed.Failed);
        Assert.Equal(BrainService.ModelUnavailableEnglish, failed.Text);
        Assert.DoesNotContain("rate limited", failed.Text);
        Assert.Equal(before, brain.History.Count);
        var ok = await brain.RespondAsync("second");
        Assert.Equal("back", ok.Text);
    }

    [Fact]
    public async Task A_response_with_no_content_and_no_calls_is_a_recoverable_failure()
    {
        var reply = await new BrainService(new FakeLlm(_ => new LlmResponse("  ", [], null)), Registry(new Counters()), new FakeGate(_ => true)).RespondAsync("x");
        Assert.True(reply.Failed);
    }

    [Fact]
    public async Task Session_memory_is_kept_across_turns()
    {
        var llm = new FakeLlm(_ => Say("one"), _ => Say("two"));
        var brain = new BrainService(llm, Registry(new Counters()), new FakeGate(_ => true));
        await brain.RespondAsync("first message");
        await brain.RespondAsync("second message");
        Assert.Contains(llm.Seen[1], m => m.Content == "first message");
        Assert.Contains(llm.Seen[1], m => m.Content == "one");
    }

    [Fact]
    public async Task Tool_results_are_bounded()
    {
        var llm = new FakeLlm(_ => Call("1", "big_tool"), m => Say(LastToolContent(m)));
        var reply = await new BrainService(llm, Registry(new Counters()), new FakeGate(_ => true)).RespondAsync("x");
        Assert.True(reply.Text.Length <= ToolRegistry.MaxResultCharacters + 20);
        Assert.EndsWith("[truncated]", reply.Text);
    }

    [Fact]
    public async Task A_failing_tool_does_not_leak_details_to_the_model_or_crash_the_turn()
    {
        var llm = new FakeLlm(_ => Call("1", "broken_tool"), m => Say(LastToolContent(m)));
        var reply = await new BrainService(llm, Registry(new Counters()), new FakeGate(_ => true)).RespondAsync("x");
        Assert.Contains("The tool failed.", reply.Text);
        Assert.DoesNotContain("secret internal detail", reply.Text);
    }

    [Fact]
    public async Task A_precheck_refusal_means_no_approval_is_requested_and_nothing_runs()
    {
        var c = new Counters();
        var gate = new FakeGate(_ => true);
        var llm = new FakeLlm(_ => Call("1", "act_tool", "{\"target\":\"bad\"}"), m => Say(LastToolContent(m)));
        var reply = await new BrainService(llm, Registry(c, _ => ToolResult.Error("refused by precheck")), gate).RespondAsync("x");
        Assert.Contains("refused by precheck", reply.Text);
        Assert.Empty(gate.Requests);
        Assert.Empty(c.Acted);
        Assert.Equal(1, c.PrecheckedActs);
    }

    [Fact]
    public async Task Cancellation_propagates_and_leaves_no_half_turn()
    {
        using var cts = new CancellationTokenSource();
        var llm = new CancellingLlm(cts);
        var brain = new BrainService(llm, Registry(new Counters()), new FakeGate(_ => true));
        var before = brain.History.Count;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => brain.RespondAsync("x", cts.Token));
        Assert.Equal(before, brain.History.Count);
    }

    private sealed class CancellingLlm(CancellationTokenSource cts) : ILlmClient
    {
        public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Say("never"));
        }
    }

    [Fact]
    public void The_registry_owns_safety_and_has_no_destructive_class()
    {
        Assert.Equal(["LowRiskAction", "ReadOnlySafe", "ReversibleAction"], Enum.GetNames<ToolSafety>().Order().ToArray());
        var registry = Registry(new Counters());
        Assert.Equal(ToolSafety.ReversibleAction, registry.Tools.Single(t => t.Name == "act_tool").Safety);
        Assert.Throws<ArgumentException>(() => new ToolRegistry([registry.Tools.First(), registry.Tools.First()]));
    }

    [Fact]
    public void The_brain_depends_on_nothing_but_the_base_library()
    {
        var refs = typeof(BrainService).Assembly.GetReferencedAssemblies().Select(a => a.Name!);
        // The only projects it may know are the dependency-free Personal Memory and Scheduling domains; everything else is the base library.
        Assert.DoesNotContain(refs, n => n.StartsWith("Jarvis.", StringComparison.Ordinal) && n is not ("Jarvis.Memory" or "Jarvis.Scheduling" or "Jarvis.Intelligence"));
        Assert.All(refs, n => Assert.True(n.StartsWith("System", StringComparison.Ordinal) || n is "Jarvis.Memory" or "Jarvis.Scheduling" or "Jarvis.Intelligence", n));
        Assert.All(typeof(Jarvis.Scheduling.SchedulerService).Assembly.GetReferencedAssemblies().Select(a => a.Name!), n => Assert.StartsWith("System", n));
        Assert.All(typeof(Jarvis.Intelligence.PersonalAgent).Assembly.GetReferencedAssemblies().Select(a => a.Name!), n => Assert.StartsWith("System", n));
        Assert.All(typeof(Jarvis.Memory.PersonalMemory).Assembly.GetReferencedAssemblies().Select(a => a.Name!), n => Assert.StartsWith("System", n));
    }

    [Fact]
    public void The_fingerprint_changes_with_the_tool_and_the_arguments()
    {
        var registry = Registry(new Counters());
        ToolArguments Args(string json) => ((ToolValidation.Valid)registry.Validate(new ToolCall("1", "act_tool", json))).Arguments;
        var a1 = ApprovalFingerprint.Of("act_tool", Args("{\"target\":\"a\"}"));
        Assert.Equal(a1, ApprovalFingerprint.Of("act_tool", Args("{\"target\":\"a\"}")));
        Assert.NotEqual(a1, ApprovalFingerprint.Of("act_tool", Args("{\"target\":\"b\"}")));
        Assert.NotEqual(a1, ApprovalFingerprint.Of("other_tool", Args("{\"target\":\"a\"}")));
    }
}
