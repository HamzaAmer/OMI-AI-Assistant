using Jarvis.Brain;

namespace Jarvis.Host;

/// <summary>
/// Asks the owner at the local console. Default is NO: only an explicit "y" or "yes" approves, anything else (including an empty
/// line or end of input) denies. The answer is bound to the exact request it was given for.
///
/// Two modes. Direct (a reader is given): the gate reads the answer itself. Routed (no reader): the chat loop is the only reader of
/// the console and hands each typed line to <see cref="TryAnswer"/>; prompts are shown one at a time, so a raw "y" can only answer the
/// one prompt that is on screen. Other commands keep running while a prompt waits.
/// </summary>
public sealed class ConsoleApprovalGate : IApprovalGate
{
    private readonly TextReader? _input;
    private readonly TextWriter _output;
    private readonly object _outputLock;
    private readonly SemaphoreSlim _onePrompt = new(1, 1);
    private readonly object _gate = new();
    private TaskCompletionSource<bool>? _pending;
    private bool _closed;

    public ConsoleApprovalGate(TextReader input, TextWriter output)
    {
        _input = input;
        _output = output;
        _outputLock = new object();
    }

    /// <summary>Routed mode: <paramref name="outputLock"/> is the lock every writer of the console output takes, so lines never interleave.</summary>
    public ConsoleApprovalGate(TextWriter output, object outputLock)
    {
        _output = output;
        _outputLock = outputLock;
    }

    public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
    {
        if (_input is not null)
        {
            Print(request);
            var answer = _input.ReadLine()?.Trim();
            var direct = IsYes(answer);
            Write(direct ? "Approved." : "Denied.");
            return new ApprovalDecision(request.CallId, request.Fingerprint, direct);
        }

        await _onePrompt.WaitAsync(cancellationToken);
        try
        {
            TaskCompletionSource<bool> waiter;
            lock (_gate)
            {
                if (_closed)
                {
                    return new ApprovalDecision(request.CallId, request.Fingerprint, false);
                }

                waiter = _pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            Print(request);
            var approved = await waiter.Task.WaitAsync(cancellationToken);
            return new ApprovalDecision(request.CallId, request.Fingerprint, approved);
        }
        finally
        {
            lock (_gate)
            {
                _pending = null;
            }

            _onePrompt.Release();
        }
    }

    /// <summary>Gives a typed line to the prompt that is on screen. False if no prompt is waiting (the line is then a normal command).</summary>
    public bool TryAnswer(string line)
    {
        TaskCompletionSource<bool>? waiter;
        lock (_gate)
        {
            waiter = _pending;
            _pending = null;
        }

        if (waiter is null)
        {
            return false;
        }

        var approved = IsYes(line.Trim());
        Write(approved ? "Approved." : "Denied.");
        waiter.TrySetResult(approved);
        return true;
    }

    /// <summary>No more answers can come (end of input or shutdown): the open prompt and every later one is denied.</summary>
    public void Close()
    {
        TaskCompletionSource<bool>? waiter;
        lock (_gate)
        {
            _closed = true;
            waiter = _pending;
            _pending = null;
        }

        waiter?.TrySetResult(false);
    }

    private static bool IsYes(string? answer) =>
        string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);

    private void Write(string text)
    {
        lock (_outputLock)
        {
            _output.WriteLine(text);
        }
    }

    private void Print(ApprovalRequest request)
    {
        lock (_outputLock)
        {
            _output.WriteLine();
            _output.WriteLine("JARVIS wants to:");
            _output.WriteLine(request.Description);
            _output.WriteLine();
            _output.WriteLine("Tool:");
            _output.WriteLine(request.ToolName);
            _output.WriteLine();
            _output.WriteLine("Arguments:");
            _output.WriteLine(request.ArgumentsDisplay);
            _output.WriteLine();
            _output.Write("Approve? [y/N] ");
        }
    }
}
