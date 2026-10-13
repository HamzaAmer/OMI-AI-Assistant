using Jarvis.Infrastructure.Computer;

namespace Jarvis.Infrastructure.Telegram;

/// <summary>
/// Delivers a file or image to the owner's private chat over Telegram. It only ever sends to the single authenticated owner id, and
/// only when a tool call asked for it in the current command: nothing is uploaded because it was merely found.
/// </summary>
public sealed class TelegramOwnerDelivery(ITelegramApi api, long ownerUserId) : IOwnerDelivery
{
    /// <summary>The Bot API accepts uploads up to 50 MB.</summary>
    public const long TelegramFileLimit = 50L * 1024 * 1024;

    public bool CanDeliver => true;

    public long MaxFileBytes => TelegramFileLimit;

    public async Task<bool> SendFileAsync(string path, string caption, CancellationToken cancellationToken)
    {
        await api.SendDocumentAsync(ownerUserId, path, string.IsNullOrEmpty(caption) ? null : caption, cancellationToken);
        return true;
    }

    public async Task<bool> SendPhotoAsync(string path, string caption, CancellationToken cancellationToken)
    {
        await api.SendPhotoAsync(ownerUserId, path, string.IsNullOrEmpty(caption) ? null : caption, cancellationToken);
        return true;
    }
}

/// <summary>Where a file the owner sends over Telegram is stored: a controlled inbox, under a safe name, never executed or opened.</summary>
public static class InboxNames
{
    public const long MaxDownloadBytes = 20L * 1024 * 1024;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string Safe(string? name)
    {
        var leaf = Path.GetFileName((name ?? string.Empty).Replace('/', '\\'));
        var cleaned = new string([.. leaf.Select(c => char.IsControl(c) || Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)]).Trim().TrimEnd('.', ' ');
        if (cleaned.Length == 0)
        {
            cleaned = "file";
        }

        var stem = Path.GetFileNameWithoutExtension(cleaned);
        if (Reserved.Contains(stem))
        {
            cleaned = "_" + cleaned;
        }

        if (cleaned.Length > 100)
        {
            var extension = Path.GetExtension(cleaned);
            cleaned = cleaned[..Math.Max(1, 100 - extension.Length)] + extension;
        }

        return cleaned;
    }
}
