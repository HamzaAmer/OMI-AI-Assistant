using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Omi.Infrastructure.Google;

/// <summary>One event of the owner's primary Google calendar. Title and location are the calendar's text: shown, never interpreted.</summary>
public sealed record GoogleEvent(string Id, string Title, DateTimeOffset StartUtc, DateTimeOffset EndUtc, bool AllDay, string? Location);

/// <summary>One message in a Gmail search result (headers and Gmail's short snippet only).</summary>
public sealed record MailSummary(string Id, string ThreadId, string From, string Subject, DateTimeOffset? Date, string Snippet, bool Unread);

/// <summary>One message read in full: its headers and its text (plain text, or the HTML part reduced to text), bounded.</summary>
public sealed record MailMessage(
    string Id, string ThreadId, string From, string To, string Subject, DateTimeOffset? Date, string Text, bool Truncated, string? MessageId, string? References);

/// <summary>
/// The owner's Google Calendar (primary calendar) and Gmail over their REST APIs. It reads and adds calendar events, searches and reads
/// mail, and sends mail; it has no other reach (no contacts, no Drive, no deleting). Whether a call may happen without the owner's tap is
/// decided by the tools and the approval gate, never here. Errors say what failed, never what Google answered.
/// </summary>
public sealed partial class GoogleApi(GoogleAccount account, HttpClient http, Func<TimeZoneInfo> zone)
{
    public const int MaxText = 5000;
    public const int MaxRecipients = 5;

    private const string Calendar = "https://www.googleapis.com/calendar/v3/calendars/primary/events";
    private const string Gmail = "https://gmail.googleapis.com/gmail/v1/users/me";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);

    public GoogleAccount Account => account;

    // ------------------------------------------------------------------ calendar

    /// <summary>Events of the primary calendar that overlap [from, to), recurring events expanded, cancelled and declined ones left out.</summary>
    public async Task<IReadOnlyList<GoogleEvent>> EventsAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, int max, CancellationToken cancellationToken)
    {
        var url = Calendar + "?singleEvents=true&orderBy=startTime&maxResults=" + Math.Clamp(max, 1, 100)
            + "&timeMin=" + Uri.EscapeDataString(fromUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
            + "&timeMax=" + Uri.EscapeDataString(toUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        using var document = await SendAsync(HttpMethod.Get, url, null, GoogleSettings.CalendarScope, cancellationToken).ConfigureAwait(false);
        var events = new List<GoogleEvent>();
        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return events;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (Str(item, "status") == "cancelled" || DeclinedBySelf(item) || ReadEvent(item) is not { } parsed)
            {
                continue;
            }

            events.Add(parsed);
        }

        return events;
    }

    /// <summary>Adds one event to the primary calendar (no guests are invited: OMI never sends invitations).</summary>
    public async Task<GoogleEvent> AddEventAsync(string title, DateTimeOffset startUtc, DateTimeOffset endUtc, string? location, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object>
        {
            ["summary"] = title,
            ["start"] = new Dictionary<string, string> { ["dateTime"] = startUtc.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture) },
            ["end"] = new Dictionary<string, string> { ["dateTime"] = endUtc.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture) },
        };
        if (!string.IsNullOrWhiteSpace(location))
        {
            body["location"] = location;
        }

        using var document = await SendAsync(HttpMethod.Post, Calendar + "?sendUpdates=none", JsonContent.Create(body), GoogleSettings.CalendarScope, cancellationToken).ConfigureAwait(false);
        return ReadEvent(document.RootElement) ?? throw new GoogleException("Google Calendar did not confirm the new event.");
    }

    // ------------------------------------------------------------------ mail

    /// <summary>The newest messages matching a Gmail search (for example "is:unread in:inbox"), with their headers and snippet.</summary>
    public async Task<IReadOnlyList<MailSummary>> SearchMailAsync(string query, int max, CancellationToken cancellationToken)
    {
        var url = Gmail + "/messages?maxResults=" + Math.Clamp(max, 1, 20) + "&q=" + Uri.EscapeDataString(query);
        using var list = await SendAsync(HttpMethod.Get, url, null, GoogleSettings.MailReadScope, cancellationToken).ConfigureAwait(false);
        if (!list.RootElement.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var ids = messages.EnumerateArray().Select(m => Str(m, "id")).Where(id => id.Length > 0).ToList();
        var details = await Task.WhenAll(ids.Select(async id =>
        {
            using var message = await SendAsync(
                HttpMethod.Get,
                Gmail + "/messages/" + Uri.EscapeDataString(id) + "?format=metadata&metadataHeaders=From&metadataHeaders=Subject&metadataHeaders=Date",
                null,
                GoogleSettings.MailReadScope,
                cancellationToken).ConfigureAwait(false);
            var root = message.RootElement;
            var headers = Headers(root);
            return new MailSummary(
                id,
                Str(root, "threadId"),
                Clean(headers.GetValueOrDefault("from"), 200),
                Clean(headers.GetValueOrDefault("subject"), 200),
                ParseDate(headers.GetValueOrDefault("date")),
                Clean(WebUtility.HtmlDecode(Str(root, "snippet")), 300),
                Labels(root).Contains("UNREAD"));
        })).ConfigureAwait(false);
        return details;
    }

    /// <summary>One message: headers and its text, bounded to <see cref="MaxText"/> characters.</summary>
    public async Task<MailMessage> ReadMailAsync(string id, CancellationToken cancellationToken)
    {
        using var message = await SendAsync(HttpMethod.Get, Gmail + "/messages/" + Uri.EscapeDataString(id) + "?format=full", null, GoogleSettings.MailReadScope, cancellationToken).ConfigureAwait(false);
        var root = message.RootElement;
        var headers = Headers(root);
        var text = root.TryGetProperty("payload", out var payload) ? BodyText(payload) : string.Empty;
        var cleaned = CleanMultiline(text);
        var truncated = cleaned.Length > MaxText;
        return new MailMessage(
            id,
            Str(root, "threadId"),
            Clean(headers.GetValueOrDefault("from"), 200),
            Clean(headers.GetValueOrDefault("to"), 400),
            Clean(headers.GetValueOrDefault("subject"), 200),
            ParseDate(headers.GetValueOrDefault("date")),
            truncated ? cleaned[..MaxText] : cleaned,
            truncated,
            headers.GetValueOrDefault("message-id"),
            headers.GetValueOrDefault("references"));
    }

    /// <summary>
    /// Sends a plain-text message from the connected account. With <paramref name="replyTo"/> it is a reply in that conversation
    /// (threaded, "Re:" subject). Returns the new message id.
    /// </summary>
    public async Task<string> SendMailAsync(IReadOnlyList<string> to, string subject, string body, MailMessage? replyTo, CancellationToken cancellationToken)
    {
        var mime = Mime(to, subject, body, replyTo);
        var payload = new Dictionary<string, string> { ["raw"] = Base64Url(Encoding.UTF8.GetBytes(mime)) };
        if (replyTo is not null && replyTo.ThreadId.Length > 0)
        {
            payload["threadId"] = replyTo.ThreadId;
        }

        using var sent = await SendAsync(HttpMethod.Post, Gmail + "/messages/send", JsonContent.Create(payload), GoogleSettings.MailSendScope, cancellationToken).ConfigureAwait(false);
        return Str(sent.RootElement, "id");
    }

    /// <summary>The address of the connected mailbox.</summary>
    public async Task<string?> MailboxAsync(CancellationToken cancellationToken)
    {
        using var profile = await SendAsync(HttpMethod.Get, Gmail + "/profile", null, GoogleSettings.MailReadScope, cancellationToken).ConfigureAwait(false);
        return Str(profile.RootElement, "emailAddress") is { Length: > 0 } address ? address : null;
    }

    // ------------------------------------------------------------------ addresses and the message format

    /// <summary>The recipients of "a@x.com, b@y.org" as plain addresses, or null when any of them is not one plain address.</summary>
    public static IReadOnlyList<string>? ParseRecipients(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parts = text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is 0 or > MaxRecipients)
        {
            return null;
        }

        var addresses = new List<string>();
        foreach (var part in parts)
        {
            if (!PlainAddress().IsMatch(part))
            {
                return null;
            }

            addresses.Add(part);
        }

        return addresses;
    }

    internal static string Mime(IReadOnlyList<string> to, string subject, string body, MailMessage? replyTo)
    {
        if (replyTo is not null && !subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase))
        {
            subject = "Re: " + subject;
        }

        var text = new StringBuilder();
        text.Append("To: ").Append(string.Join(", ", to)).Append("\r\n");
        text.Append("Subject: ").Append(EncodedWord(subject)).Append("\r\n");
        if (replyTo?.MessageId is { Length: > 0 } parent && HeaderSafe(parent))
        {
            text.Append("In-Reply-To: ").Append(parent).Append("\r\n");
            var references = replyTo.References is { Length: > 0 } earlier && HeaderSafe(earlier) ? earlier + " " + parent : parent;
            text.Append("References: ").Append(references).Append("\r\n");
        }

        text.Append("MIME-Version: 1.0\r\n");
        text.Append("Content-Type: text/plain; charset=\"UTF-8\"\r\n");
        text.Append("Content-Transfer-Encoding: base64\r\n\r\n");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(body.Replace("\r\n", "\n").Replace("\n", "\r\n")));
        for (var i = 0; i < encoded.Length; i += 76)
        {
            text.Append(encoded, i, Math.Min(76, encoded.Length - i)).Append("\r\n");
        }

        return text.ToString();
    }

    // A header value that is plain ASCII stays as it is; anything else (Arabic) is one RFC 2047 encoded word.
    private static string EncodedWord(string value) =>
        value.All(c => c is >= ' ' and <= '~') ? value : "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "?=";

    private static bool HeaderSafe(string value) => value.Length <= 2000 && value.All(c => c is >= ' ' and <= '~');

    [GeneratedRegex(@"^[A-Za-z0-9._%+\-']+@[A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?)+$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainAddress();

    // ------------------------------------------------------------------ HTTP

    private async Task<JsonDocument> SendAsync(HttpMethod method, string url, HttpContent? content, string scope, CancellationToken cancellationToken)
    {
        if (!account.IsConnected)
        {
            throw new GoogleException(GoogleSettings.NotConnected, reconnect: true);
        }

        if (!account.Allows(scope))
        {
            throw new GoogleException("This Google permission was not granted when the owner connected Google. Connecting again on the Settings page can grant it.", reconnect: true);
        }

        // The body is read once, so a retry sends the same bytes (a sent request disposes its content).
        byte[]? payload = null;
        var contentType = content?.Headers.ContentType;
        if (content is not null)
        {
            using (content)
            {
                payload = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // One retry with a fresh token: a token can be revoked or expire between two requests.
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, url);
            if (payload is not null)
            {
                request.Content = new ByteArrayContent(payload);
                request.Content.Headers.ContentType = contentType;
            }

            await account.AuthorizeAsync(request, cancellationToken).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GoogleException("Google did not answer in time.");
            }
            catch (HttpRequestException)
            {
                throw new GoogleException("Google could not be reached (no connection?).");
            }

            using (response)
            {
                if (GoogleAccount.IsAuthFailure(response.StatusCode) && attempt == 0)
                {
                    account.Forget();
                    continue;
                }

                var document = await GoogleAccount.ReadJsonAsync(response, timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return document ?? JsonDocument.Parse("{}");
                }

                document?.Dispose();
                throw (int)response.StatusCode switch
                {
                    401 => new GoogleException("Google refused OMI's access. The owner connects Google again on the Settings page.", reconnect: true),
                    403 => new GoogleException("Google refused this request (permission, or the Gmail/Calendar API is not enabled in the owner's Google Cloud project)."),
                    404 => new GoogleException("Google did not find that item."),
                    429 => new GoogleException("Google is limiting requests right now; try again in a minute."),
                    _ => new GoogleException($"Google answered with an error (HTTP {(int)response.StatusCode})."),
                };
            }
        }
    }

    // ------------------------------------------------------------------ reading Google's JSON

    private GoogleEvent? ReadEvent(JsonElement item)
    {
        if (!item.TryGetProperty("start", out var start) || !item.TryGetProperty("end", out var end))
        {
            return null;
        }

        var allDay = start.TryGetProperty("date", out _);
        if (When(start) is not { } from || When(end) is not { } to)
        {
            return null;
        }

        var title = Clean(Str(item, "summary"), 200);
        var location = Clean(Str(item, "location"), 200);
        return new GoogleEvent(Str(item, "id"), title.Length == 0 ? "(no title)" : title, from, to, allDay, location.Length == 0 ? null : location);
    }

    // A timed event has a dateTime with its offset; an all-day event only a date, which is that day in the owner's time zone.
    private DateTimeOffset? When(JsonElement point)
    {
        if (point.TryGetProperty("dateTime", out var dateTime) && DateTimeOffset.TryParse(dateTime.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            return at.ToUniversalTime();
        }

        if (point.TryGetProperty("date", out var date) && DateOnly.TryParseExact(date.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, zone().GetUtcOffset(local)).ToUniversalTime();
        }

        return null;
    }

    private static bool DeclinedBySelf(JsonElement item) =>
        item.TryGetProperty("attendees", out var attendees) && attendees.ValueKind == JsonValueKind.Array
        && attendees.EnumerateArray().Any(a => a.TryGetProperty("self", out var self) && self.ValueKind == JsonValueKind.True && Str(a, "responseStatus") == "declined");

    private static Dictionary<string, string> Headers(JsonElement message)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (message.TryGetProperty("payload", out var payload) && payload.TryGetProperty("headers", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var header in list.EnumerateArray())
            {
                var name = Str(header, "name").ToLowerInvariant();
                if (name.Length > 0 && !headers.ContainsKey(name))
                {
                    headers[name] = Str(header, "value");
                }
            }
        }

        return headers;
    }

    private static HashSet<string> Labels(JsonElement message) =>
        message.TryGetProperty("labelIds", out var labels) && labels.ValueKind == JsonValueKind.Array
            ? new HashSet<string>(labels.EnumerateArray().Select(l => l.GetString() ?? string.Empty), StringComparer.Ordinal)
            : [];

    /// <summary>The message's text: the first text/plain part, else the first text/html part reduced to text.</summary>
    internal static string BodyText(JsonElement payload)
    {
        return Find(payload, "text/plain") is { } plain ? plain
            : Find(payload, "text/html") is { } html ? HtmlToText(html)
            : string.Empty;

        static string? Find(JsonElement part, string type)
        {
            if (Str(part, "mimeType").StartsWith(type, StringComparison.OrdinalIgnoreCase) && part.TryGetProperty("body", out var body) && Str(body, "data") is { Length: > 0 } data)
            {
                return Decode(data);
            }

            if (part.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in parts.EnumerateArray())
                {
                    if (Find(child, type) is { } found)
                    {
                        return found;
                    }
                }
            }

            return null;
        }
    }

    internal static string HtmlToText(string html)
    {
        var text = Regex.Replace(html, @"<(script|style)[^>]*>.*?</\1\s*>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        text = Regex.Replace(text, @"<\s*(br|/p|/div|/tr|/li|/h\d)\b[^>]*>", "\n", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        text = Regex.Replace(text, "<[^>]+>", " ", RegexOptions.None, TimeSpan.FromSeconds(1));
        return WebUtility.HtmlDecode(text);
    }

    private static string Decode(string data)
    {
        try
        {
            var padded = data.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // "Thu, 22 Oct 2026 08:15:00 +0300 (EEST)": drop the comment and the weekday (a wrong one would fail the whole date) and write
        // the offset as "+03:00", then read it.
        var plain = Regex.Replace(value, @"\s*\([^)]*\)\s*$", string.Empty);
        plain = Regex.Replace(plain, @"^\s*[A-Za-z]{3},\s*", string.Empty);
        plain = Regex.Replace(plain, @"([+-]\d{2})(\d{2})$", "$1:$2");
        return DateTimeOffset.TryParse(plain, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var at) ? at.ToUniversalTime() : null;
    }

    private static string Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    /// <summary>One line of someone else's text: no control characters, whitespace collapsed, clipped.</summary>
    internal static string Clean(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var single = Regex.Replace(new string([.. text.Select(c => char.IsControl(c) ? ' ' : c)]), @"\s+", " ").Trim();
        return single.Length > max ? single[..max] + "…" : single;
    }

    // Several lines of someone else's text: line breaks kept (at most two in a row), other control characters removed.
    private static string CleanMultiline(string text)
    {
        var kept = new string([.. text.Replace("\r\n", "\n").Select(c => c == '\n' ? c : char.IsControl(c) ? ' ' : c)]);
        kept = Regex.Replace(kept, @"[ \t ]+", " ");
        kept = Regex.Replace(kept, @" ?\n ?", "\n");
        return Regex.Replace(kept, @"\n{3,}", "\n\n").Trim();
    }
}
