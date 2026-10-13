using System.Collections.Concurrent;
using System.Security.Cryptography;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.Telegram;

/// <summary>An approval that is waiting for the owner, as another surface may show it. It carries no arguments and no ids beyond its own.</summary>
public sealed record PendingApprovalInfo(string Id, string ToolName, string Summary, string CommandId, DateTimeOffset ExpiresAt);

public enum ApprovalResolution
{
    Approved,
    Denied,
    Expired,
}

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

    /// <summary>Raised when an approval was created and is waiting for the owner. Lets another view of the same authority (the desktop) show it.</summary>
    public event Action<PendingApprovalInfo>? Created;

    /// <summary>Raised once when an approval was decided or expired, whichever surface decided it.</summary>
    public event Action<string, ApprovalResolution>? Resolved;

    /// <summary>
    /// Records the owner's decision made on another surface (the desktop) through the same one-time store as a Telegram tap: an atomic,
    /// once-only transition, so the other surface can never apply it again. Returns false if it was already decided or expired.
    /// </summary>
    public bool Decide(string id, bool approve)
    {
        if (store.TryDecide(id, ownerUserId, approve, Now()) != DecisionOutcome.Applied)
        {
            return false;
        }

        TryResolve(id, approve);
        if (_messages.TryGetValue(id, out var messageId) && messageId > 0)
        {
            _ = TryEditAsync(messageId, approve ? "✅ Approved (from the desktop)." : DeniedText);
            if (!approve)
            {
                _messages.TryRemove(id, out _);
            }
        }

        return true;
    }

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
            Created?.Invoke(new PendingApprovalInfo(id, request.ToolName, request.Description, request.CommandId, time.GetUtcNow() + Lifetime));
            var messageId = 0;
            try
            {
                messageId = await api.SendTextAsync(
                    ownerUserId, summary, [new TelegramButton("✅ Approve", ApproveMarker + id), new TelegramButton("❌ Deny", DenyMarker + id)], cancellationToken);
                _messages[id] = messageId;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The chat is unreachable: the approval is still valid and can be decided on the desktop.
            }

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
                    Resolved?.Invoke(id, ApprovalResolution.Expired);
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
    internal bool TryResolve(string id, bool approved)
    {
        var resolved = _waiting.TryGetValue(id, out var waiter) && waiter.TrySetResult(approved);
        if (resolved)
        {
            Resolved?.Invoke(id, approved ? ApprovalResolution.Approved : ApprovalResolution.Denied);
        }

        return resolved;
    }

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();

    private async Task TryEditAsync(int messageId, string text)
    {
        if (messageId <= 0)
        {
            return;
        }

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
