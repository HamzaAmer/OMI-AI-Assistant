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
                ? new TelegramMessage(m.From?.Id ?? 0, m.Chat.Id, m.Chat.Type == ChatType.Private, m.Text) { File = AttachmentOf(m) }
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
