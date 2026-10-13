using System.Collections.Concurrent;
using System.Security.Cryptography;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.Telegram;

/// <summary>
/// The Telegram implementation of the Brain's approval gate. It never decides anything: it persists a pending approval, shows the
/// owner Approve/Deny buttons and waits until the owner's callback is recorded (see <see cref="TelegramTransport"/>) or the approval
/// expires. Expiry and "no answer" mean Denied. The callback carries only the opaque approval id.
/// </summary>
public sealed class TelegramApprovalGate(
    ITelegramApi api, PendingApprovalStore store, long ownerUserId, TimeProvider time, TimeSpan? lifetime = null) : IApprovalGate
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);

    public const string ApproveMarker = "a:";

    public const string DenyMarker = "d:";

    public const string ExpiredText = "⌛ Request expired.";

    public const string DeniedText = "❌ Denied.";

    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _waiting = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _messages = new(StringComparer.Ordinal);

    // Any number of approvals can be pending at once. Each has its own opaque id, its own waiter and its own message, so answering one
    // can never release, edit or authorize another.

    private TimeSpan Lifetime => lifetime ?? DefaultLifetime;

    public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        // What the owner sees is only the plain description of the action. Ids, fingerprints, tool names and raw arguments stay internal.
        var summary = $"JARVIS wants to:\n{request.Description}";
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = waiter;
        try
        {
            store.Create(id, ownerUserId, request.ToolName, request.CanonicalArguments, request.Fingerprint, summary, Now(), Lifetime);
            var messageId = await api.SendTextAsync(
                ownerUserId, summary, [new TelegramButton("✅ Approve", ApproveMarker + id), new TelegramButton("❌ Deny", DenyMarker + id)], cancellationToken);
            _messages[id] = messageId;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Lifetime);
            try
            {
                var approved = await waiter.Task.WaitAsync(timeout.Token);
                if (!approved)
                {
                    _messages.TryRemove(id, out _);
                }

                return new ApprovalDecision(request.CallId, request.Fingerprint, approved, id);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Time is up. If the owner decided at the very last moment, that decision stands; otherwise it expires and nothing runs.
                if (store.TryExpire(id, Now()))
                {
                    await TryEditAsync(messageId, ExpiredText);
                    _messages.TryRemove(id, out _);
                    return new ApprovalDecision(request.CallId, request.Fingerprint, false, id);
                }

                return new ApprovalDecision(request.CallId, request.Fingerprint, store.Get(id)?.State == ApprovalState.Approved, id);
            }
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    /// <summary>The Telegram message of this one approval, if it is still waiting for its result.</summary>
    internal bool TryTakeMessage(string approvalId, out int messageId) => _messages.TryRemove(approvalId, out messageId);

    /// <summary>Hands a recorded decision to the Brain turn still waiting for it. False if none is waiting (for example after a restart).</summary>
    internal bool TryResolve(string id, bool approved) => _waiting.TryGetValue(id, out var waiter) && waiter.TrySetResult(approved);

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();

    private async Task TryEditAsync(int messageId, string text)
    {
        try
        {
            await api.EditTextAsync(ownerUserId, messageId, text, CancellationToken.None);
        }
        catch (Exception)
        {
            // Cosmetic only; the decision is already recorded.
        }
    }
}
