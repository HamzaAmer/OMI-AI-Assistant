using System.Security.Cryptography;
using System.Text;

namespace Jarvis.Brain;

/// <summary>What the owner is shown when a tool needs approval. It is bound to one call by <see cref="CallId"/> and <see cref="Fingerprint"/>.</summary>
public sealed record ApprovalRequest(string CallId, string ToolName, string Description, string ArgumentsDisplay, string Fingerprint, string CanonicalArguments = "{}", string CommandId = "");

/// <summary>
/// The owner's answer. It names the exact call and arguments it answers, so an answer to one request can never approve another:
/// the Brain executes only when both match the pending call.
/// </summary>
public sealed record ApprovalDecision(string CallId, string Fingerprint, bool Approved, string? ApprovalId = null);

/// <summary>Asks the owner. The local console implements it today; a Telegram transport can implement it later for the same Brain.</summary>
public interface IApprovalGate
{
    Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default);
}

public static class ApprovalFingerprint
{
    public static string Of(string toolName, ToolArguments arguments) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(toolName + "\n" + arguments.Canonical)));
}
