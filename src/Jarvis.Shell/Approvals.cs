using System.Collections.Concurrent;
using System.Security.Cryptography;
using Jarvis.Brain;
using Jarvis.Infrastructure.Telegram;

namespace Jarvis.Shell;

public sealed record ApprovalRaised(string Id, string Summary, string CommandId, DateTimeOffset ExpiresAt);

/// <summary>
/// The one approval authority the desktop shows and decides through. With Telegram configured it IS the Telegram gate's store and
/// waiters (so a tap on either surface resolves the same request once); without Telegram it is the local gate below. The shell never
/// keeps an approval of its own.
/// </summary>
public interface IApprovalAuthority
{
    event Action<ApprovalRaised>? Raised;

    event Action<string, ApprovalCardState>? Resolved;

    /// <summary>Decides one pending approval. False if it was already decided, expired or unknown.</summary>
    bool Decide(string id, bool approve);
}

/// <summary>Presents the Telegram gate's approvals to the shell and decides them through the same durable one-time store.</summary>
public sealed class TelegramApprovalAuthority : IApprovalAuthority
{
    private readonly TelegramApprovalGate _gate;

    public TelegramApprovalAuthority(TelegramApprovalGate gate)
    {
        _gate = gate;
        gate.Created += info => Raised?.Invoke(new ApprovalRaised(info.Id, info.Summary, info.CommandId, info.ExpiresAt));
        gate.Resolved += (id, resolution) => Resolved?.Invoke(id, resolution switch
        {
            ApprovalResolution.Approved => ApprovalCardState.Approved,
            ApprovalResolution.Denied => ApprovalCardState.Denied,
            _ => ApprovalCardState.Expired,
        });
    }

    public event Action<ApprovalRaised>? Raised;

    public event Action<string, ApprovalCardState>? Resolved;

    public bool Decide(string id, bool approve) => _gate.Decide(id, approve);
}

/// <summary>The approval gate used when Telegram is not configured: same contract, expiry and once-only decision, owner-local.</summary>
public sealed class LocalApprovalGate(TimeSpan? lifetime = null, TimeProvider? time = null) : IApprovalGate, IApprovalAuthority
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _waiting = new(StringComparer.Ordinal);

    public event Action<ApprovalRaised>? Raised;

    public event Action<string, ApprovalCardState>? Resolved;

    public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = waiter;
        var span = lifetime ?? DefaultLifetime;
        Raised?.Invoke(new ApprovalRaised(id, request.Description, request.CommandId, (time ?? TimeProvider.System).GetUtcNow() + span));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(span);
            try
            {
                return new ApprovalDecision(request.CallId, request.Fingerprint, await waiter.Task.WaitAsync(timeout.Token), id);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (_waiting.TryRemove(id, out _))
                {
                    Resolved?.Invoke(id, ApprovalCardState.Expired);
                }

                return new ApprovalDecision(request.CallId, request.Fingerprint, false, id);
            }
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    public bool Decide(string id, bool approve)
    {
        if (!_waiting.TryRemove(id, out var waiter) || !waiter.TrySetResult(approve))
        {
            return false;
        }

        Resolved?.Invoke(id, approve ? ApprovalCardState.Approved : ApprovalCardState.Denied);
        return true;
    }
}

/// <summary>A short consequence line shown on an approval card, derived from the plain description the Brain produced.</summary>
public static class ApprovalWording
{
    public static string? WarningFor(string summary)
    {
        if (summary.Contains("PERMANENTLY", StringComparison.OrdinalIgnoreCase) || summary.Contains("permanently deletes", StringComparison.OrdinalIgnoreCase))
        {
            return "This cannot be undone.";
        }

        if (summary.Contains("Recycle Bin", StringComparison.OrdinalIgnoreCase))
        {
            return "You can restore it from the Recycle Bin.";
        }

        if (summary.Contains("REPLACE", StringComparison.Ordinal) || summary.Contains("Replace the whole content", StringComparison.Ordinal))
        {
            return "Existing content will be replaced.";
        }

        if (summary.Contains("Restart", StringComparison.OrdinalIgnoreCase) || summary.Contains("Shut down", StringComparison.OrdinalIgnoreCase)
            || summary.Contains("sleep", StringComparison.OrdinalIgnoreCase) || summary.Contains("Hibernate", StringComparison.OrdinalIgnoreCase))
        {
            return "Unsaved work in open applications may be lost.";
        }

        if (summary.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase))
        {
            return "This may disconnect remote access to JARVIS.";
        }

        return null;
    }
}
