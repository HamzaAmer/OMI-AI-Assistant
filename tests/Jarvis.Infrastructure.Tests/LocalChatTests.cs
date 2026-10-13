using System.Collections.Concurrent;
using Jarvis.Brain;
using Jarvis.Host;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

public class LocalChatTests
{
    /// <summary>A console input that hands out lines when the test says so, like a person typing.</summary>
    private sealed class TypedInput : TextReader
    {
        private readonly BlockingCollection<string?> _lines = [];

        public void Type(string? line) => _lines.Add(line);

        public override string? ReadLine() => _lines.Take();

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            new(Task.Run(() => (string?)_lines.Take(cancellationToken), cancellationToken));
    }

    private sealed class EchoLlm : ILlmClient
    {
        public readonly TaskCompletionSource ReleaseSlow = new();
        public int MaxInFlight;
        private int _inFlight;

        public async Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref _inFlight);
            lock (this) { MaxInFlight = Math.Max(MaxInFlight, now); }
            try
            {
                var last = messages.Last(m => m.Role == ChatRole.User).Content!;
                if (last == "slow")
                {
                    await ReleaseSlow.Task.WaitAsync(cancellationToken);
                }
                else
                {
                    await Task.Delay(10, cancellationToken);
                }

                return new LlmResponse("answer to " + last, [], "test/model");
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    private sealed class NoStatus : ISystemStatusProvider
    {
        public SystemStatus Read() => throw new InvalidOperationException("not used");
    }

    private sealed class NoopExecutor : IReversibleActionExecutor
    {
        public Task<ToolResult> ExecuteAsync(string toolName, ToolArguments approvedArguments, CancellationToken cancellationToken = default) =>
            Task.FromResult(ToolResult.Error("not used"));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "condition was not met in time");
    }

    private sealed class LockedWriter : StringWriter
    {
        public string Snapshot()
        {
            lock (this) { return ToString(); }
        }

        public override void Write(char value)
        {
            lock (this) { base.Write(value); }
        }

        public override void Write(string? value)
        {
            lock (this) { base.Write(value); }
        }

        public override void WriteLine(string? value)
        {
            lock (this) { base.WriteLine(value); }
        }

        public override void WriteLine()
        {
            lock (this) { base.WriteLine(); }
        }
    }

    [Fact]
    public async Task Lines_typed_while_a_slow_command_runs_are_accepted_and_finish_first()
    {
        var input = new TypedInput();
        var output = new LockedWriter();
        var llm = new EchoLlm();
        var run = ChatCommand.RunAsync(n => n == "GROQ_API_KEY" ? "k" : null, _ => llm, new NoStatus(), () => new NoopExecutor(), input, output, new StringWriter());

        input.Type("slow");
        input.Type("fast one");
        input.Type("fast two");
        input.Type("fast three");
        await WaitForAsync(() => new[] { "fast one", "fast two", "fast three" }.All(n => output.Snapshot().Contains("answer to " + n)));
        Assert.DoesNotContain("answer to slow", output.Snapshot());

        llm.ReleaseSlow.SetResult();
        await WaitForAsync(() => output.Snapshot().Contains("answer to slow"));
        input.Type("exit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30)));

        var text = output.Snapshot();
        Assert.True(text.IndexOf("answer to fast one", StringComparison.Ordinal) < text.IndexOf("answer to slow", StringComparison.Ordinal));
        Assert.Contains("Goodbye.", text);
        Assert.DoesNotContain("busy", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_burst_of_console_lines_produces_whole_readable_result_blocks()
    {
        var input = new TypedInput();
        var output = new LockedWriter();
        var llm = new EchoLlm();
        var run = ChatCommand.RunAsync(n => n == "GROQ_API_KEY" ? "k" : null, _ => llm, new NoStatus(), () => new NoopExecutor(), input, output, new StringWriter());

        for (var i = 0; i < 24; i++)
        {
            input.Type("command " + i);
        }

        input.Type("exit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(60)));

        var lines = output.Snapshot().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var results = lines.Select((l, i) => (l, i)).Where(x => x.l.StartsWith("JARVIS: answer to ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(24, results.Length);
        foreach (var (line, index) in results)
        {
            var request = line["JARVIS: answer to ".Length..];
            Assert.StartsWith("  [model: test/model", lines[index + 1]);
            Assert.Equal($"  [request: {request}]", lines[index + 2]);
        }

        Assert.InRange(llm.MaxInFlight, 1, 2);
    }

    [Fact]
    public async Task Local_approval_prompts_are_shown_one_at_a_time_and_a_raw_y_answers_only_the_prompt_on_screen()
    {
        var output = new LockedWriter();
        var gate = new ConsoleApprovalGate(output, new object());
        var first = gate.RequestAsync(new ApprovalRequest("c1", "close_application", "Close A", "target = a", "FP1"));
        var second = gate.RequestAsync(new ApprovalRequest("c2", "close_application", "Close B", "target = b", "FP2"));
        await WaitForAsync(() => output.Snapshot().Contains("Close A"));
        await Task.Delay(50);
        Assert.DoesNotContain("Close B", output.Snapshot());
        Assert.False(second.IsCompleted);

        Assert.True(gate.TryAnswer("y"));
        var decision = await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(decision.Approved);
        Assert.Equal("c1", decision.CallId);

        await WaitForAsync(() => output.Snapshot().Contains("Close B"));
        Assert.True(gate.TryAnswer("nope"));
        var denied = await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(denied.Approved);
        Assert.Equal("c2", denied.CallId);

        // With nothing on screen a typed "y" is not an answer to anything.
        Assert.False(gate.TryAnswer("y"));
    }

    [Fact]
    public async Task Closing_the_console_denies_open_and_later_prompts()
    {
        var gate = new ConsoleApprovalGate(new StringWriter(), new object());
        var open = gate.RequestAsync(new ApprovalRequest("c1", "t", "d", "a", "f"));
        await Task.Delay(50);
        gate.Close();
        Assert.False((await open.WaitAsync(TimeSpan.FromSeconds(10))).Approved);
        Assert.False((await gate.RequestAsync(new ApprovalRequest("c2", "t", "d", "a", "f"))).Approved);
    }

    [Fact]
    public async Task Cancelling_the_host_stops_in_flight_commands_cleanly()
    {
        var input = new TypedInput();
        var output = new LockedWriter();
        var llm = new EchoLlm();
        using var cancel = new CancellationTokenSource();
        var run = ChatCommand.RunAsync(n => n == "GROQ_API_KEY" ? "k" : null, _ => llm, new NoStatus(), () => new NoopExecutor(), input, output, new StringWriter(), cancel.Token);
        input.Type("slow");
        await Task.Delay(100);

        await cancel.CancelAsync();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.DoesNotContain("answer to slow", output.Snapshot());
        Assert.Contains("Goodbye.", output.Snapshot());
    }
}
