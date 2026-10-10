using Jarvis.Brain;

namespace Jarvis.Host;

/// <summary>
/// Asks the owner at the local console. Default is NO: only an explicit "y" or "yes" approves, anything else (including an empty
/// line or end of input) denies. The answer is bound to the exact request it was given for.
/// </summary>
public sealed class ConsoleApprovalGate(TextReader input, TextWriter output) : IApprovalGate
{
    public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
    {
        output.WriteLine();
        output.WriteLine("JARVIS wants to:");
        output.WriteLine(request.Description);
        output.WriteLine();
        output.WriteLine("Tool:");
        output.WriteLine(request.ToolName);
        output.WriteLine();
        output.WriteLine("Arguments:");
        output.WriteLine(request.ArgumentsDisplay);
        output.WriteLine();
        output.Write("Approve? [y/N] ");

        var answer = input.ReadLine()?.Trim();
        var approved = string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
        output.WriteLine(approved ? "Approved." : "Denied.");
        return Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, approved));
    }
}
