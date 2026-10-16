using global::Telegram.Bot;
using global::Telegram.Bot.Types;
using global::Telegram.Bot.Types.Enums;
using global::Telegram.Bot.Types.ReplyMarkups;

namespace Jarvis.Infrastructure.Telegram;

/// <summary>The real Telegram Bot API through the Telegram.Bot library (long polling).</summary>
public sealed class TelegramBotApi(string token, HttpClient? http = null) : ITelegramApi
{
    private readonly TelegramBotClient _client = new(token, http);

    public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var updates = await _client.GetUpdates(
            offset > int.MaxValue ? int.MaxValue : (int)offset, null, timeoutSeconds, [UpdateType.Message, UpdateType.CallbackQuery], cancellationToken);
        return [.. updates.Select(u => new TelegramUpdate(
            u.Id,
            u.Message is { } m
                ? new TelegramMessage(m.From?.Id ?? 0, m.Chat.Id, m.Chat.Type == ChatType.Private, m.Text)
                {
                    File = AttachmentOf(m),
                    Voice = m.Voice is { } v ? new TelegramVoice(v.FileId, v.FileUniqueId, v.Duration, v.FileSize ?? 0, v.MimeType) : null,
                }
                : null,
            u.CallbackQuery is { } c ? new TelegramCallback(c.Id, c.From.Id, c.Message?.Chat.Id ?? 0, c.Message?.Id ?? 0, c.Data) : null))];
    }

    public async Task<int> SendTextAsync(long chatId, string text, IReadOnlyList<TelegramButton>? buttons, CancellationToken cancellationToken)
    {
        ReplyMarkup? markup = buttons is { Count: > 0 }
            ? new InlineKeyboardMarkup(buttons.Select(b => InlineKeyboardButton.WithCallbackData(b.Text, b.Data)))
            : null;
        var sent = await _client.SendMessage(chatId, text, replyMarkup: markup, cancellationToken: cancellationToken);
        return sent.Id;
    }

    private static TelegramFile? AttachmentOf(global::Telegram.Bot.Types.Message message)
    {
        if (message.Document is { } document)
        {
            return new TelegramFile(document.FileId, document.FileName ?? "file", document.FileSize ?? 0);
        }

        if (message.Photo is { Length: > 0 } photos)
        {
            var largest = photos[^1];
            return new TelegramFile(largest.FileId, "photo.jpg", largest.FileSize ?? 0);
        }

        return null;
    }

    public async Task SendDocumentAsync(long chatId, string path, string? caption, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        await _client.SendDocument(chatId, InputFile.FromStream(stream, Path.GetFileName(path)), caption, cancellationToken: cancellationToken);
    }

    public async Task SendPhotoAsync(long chatId, string path, string? caption, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        await _client.SendPhoto(chatId, InputFile.FromStream(stream, Path.GetFileName(path)), caption, cancellationToken: cancellationToken);
    }

    public async Task<byte[]> DownloadBytesAsync(string fileId, long maxBytes, CancellationToken cancellationToken)
    {
        await using var buffer = new BoundedMemoryStream(maxBytes);
        await _client.GetInfoAndDownloadFile(fileId, buffer, cancellationToken);
        return buffer.ToArray();
    }

    // A download that grows past the bound is cut off instead of filling memory.
    private sealed class BoundedMemoryStream(long limit) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Check(count);
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        private void Check(int count)
        {
            if (Length + count > limit)
            {
                throw new IOException("The download is larger than allowed.");
            }
        }
    }

    public async Task DownloadFileAsync(string fileId, string destinationPath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await _client.GetInfoAndDownloadFile(fileId, stream, cancellationToken);
    }

    public async Task EditTextAsync(long chatId, int messageId, string text, CancellationToken cancellationToken) =>
        await _client.EditMessageText(chatId, messageId, text, cancellationToken: cancellationToken);

    public async Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken cancellationToken) =>
        await _client.AnswerCallbackQuery(callbackId, text, cancellationToken: cancellationToken);

    public async Task SendTypingAsync(long chatId, CancellationToken cancellationToken) =>
        await _client.SendChatAction(chatId, ChatAction.Typing, cancellationToken: cancellationToken);
}
