using System.Diagnostics.CodeAnalysis;
using Jarvis.Voice;

namespace Jarvis.Infrastructure.Telegram;

/// <summary>
/// Telegram settings read only from the environment. The owner is identified by the numeric Telegram user id, never by username.
/// The token is never printed: <see cref="ToString"/> hides it.
/// </summary>
public sealed record TelegramSettings
{
    public const string TokenVariable = "JARVIS_TELEGRAM_BOT_TOKEN";

    public const string OwnerVariable = "JARVIS_TELEGRAM_ALLOWED_USER_ID";

    private TelegramSettings(string token, long ownerUserId)
    {
        Token = token;
        OwnerUserId = ownerUserId;
    }

    public string Token { get; }

    public long OwnerUserId { get; }

    public static bool TryLoad(Func<string, string?> getEnvironmentVariable, [NotNullWhen(true)] out TelegramSettings? settings, out string error)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        settings = null;
        var token = getEnvironmentVariable(TokenVariable)?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            error = $"{TokenVariable} is not set. Create a bot with @BotFather, set the token in your Windows environment, restart the terminal, and try again.";
            return false;
        }

        var owner = getEnvironmentVariable(OwnerVariable)?.Trim();
        if (string.IsNullOrEmpty(owner))
        {
            error = $"{OwnerVariable} is not set. Set your numeric Telegram user id (not your username) and try again.";
            return false;
        }

        if (!long.TryParse(owner, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            error = $"{OwnerVariable} must be a positive number: your numeric Telegram user id, not your username.";
            return false;
        }

        settings = new TelegramSettings(token, id);
        error = string.Empty;
        return true;
    }

    public override string ToString() => $"TelegramSettings {{ OwnerUserId = {OwnerUserId}, Token = (hidden) }}";
}

public sealed record TelegramUpdate(long UpdateId, TelegramMessage? Message, TelegramCallback? Callback);

public sealed record TelegramMessage(long UserId, long ChatId, bool IsPrivate, string? Text)
{
    /// <summary>A document or photo the sender attached, if any.</summary>
    public TelegramFile? File { get; init; }

    /// <summary>A voice note (the voice property of a Bot API message: OGG/Opus), if the sender recorded one.</summary>
    public TelegramVoice? Voice { get; init; }
}

/// <summary>Metadata of a Telegram voice note. The audio itself is fetched by <see cref="FileId"/> only when the note is accepted.</summary>
public sealed record TelegramVoice(string FileId, string UniqueId, int DurationSeconds, long Size, string? MimeType);

public sealed record TelegramFile(string FileId, string FileName, long Size);

public sealed record TelegramCallback(string Id, long UserId, long ChatId, int MessageId, string? Data);

public sealed record TelegramButton(string Text, string Data);

/// <summary>
/// What the Telegram transport needs to understand a voice note: the shared speech-to-text provider (never ElevenLabs directly), the
/// shared speech lexicon, the language hint and the size and length bounds that keep one note to one bounded request.
/// </summary>
public sealed record TelegramVoiceNotes(IFileSttProvider Stt, SpeechLexicon Lexicon, string Language = "auto", long MaxBytes = 5 * 1024 * 1024, int MaxSeconds = 120);

/// <summary>The small slice of Telegram JARVIS uses. The real client wraps Telegram.Bot; tests use a fake. No token or user data is logged by it.</summary>
public interface ITelegramApi
{
    Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken cancellationToken);

    Task<int> SendTextAsync(long chatId, string text, IReadOnlyList<TelegramButton>? buttons, CancellationToken cancellationToken);

    /// <summary>Replaces a message's text and removes its buttons.</summary>
    Task EditTextAsync(long chatId, int messageId, string text, CancellationToken cancellationToken);

    Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken cancellationToken);

    Task SendTypingAsync(long chatId, CancellationToken cancellationToken);

    /// <summary>Sends one local file as a document. Only called for a file the owner explicitly asked to receive.</summary>
    Task SendDocumentAsync(long chatId, string path, string? caption, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    Task SendPhotoAsync(long chatId, string path, string? caption, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>
    /// Downloads a file the owner sent into memory (by Telegram file id only, never a URL), refusing more than <paramref name="maxBytes"/>.
    /// Nothing is written to disk.
    /// </summary>
    Task<byte[]> DownloadBytesAsync(string fileId, long maxBytes, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>Downloads a file the owner sent to <paramref name="destinationPath"/>.</summary>
    Task DownloadFileAsync(string fileId, string destinationPath, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
