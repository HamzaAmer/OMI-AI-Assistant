using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Omi.Infrastructure.Google;

/// <summary>What connecting Google produced: the long-lived grant, the mailbox it belongs to and the permissions the owner allowed.</summary>
public sealed record GoogleConnection(string RefreshToken, string? Account, string Scopes);

/// <summary>
/// Connects the owner's Google account the way Google asks desktop apps to: the owner signs in and agrees in their own browser, Google
/// sends the browser back to a one-time listener on this PC (127.0.0.1 only, a random port), and the code it carries is exchanged for
/// a grant, protected by PKCE and a random state. OMI never sees the Google password. The client id and secret are the owner's own
/// (a "Desktop app" OAuth client in their Google Cloud project).
/// </summary>
public static class GoogleConnect
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private const int MaxRequestBytes = 16 * 1024;

    /// <summary>Runs the whole flow. <paramref name="openBrowser"/> opens the consent page; the rest happens on this PC.</summary>
    public static async Task<GoogleConnection> ConnectAsync(
        string clientId, string clientSecret, HttpClient http, Action<Uri> openBrowser, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            openBrowser(AuthorizeUri(clientId, redirect, challenge, state));

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(timeout);
            string code;
            try
            {
                code = await ReceiveCodeAsync(listener, state, wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GoogleException("Connecting Google timed out: the browser did not come back. Try again.");
            }

            return await ExchangeAsync(clientId, clientSecret, http, code, redirect, verifier, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Tells Google to end the grant (best effort: disconnecting in OMI forgets it either way).</summary>
    public static async Task<bool> RevokeAsync(string refreshToken, HttpClient http, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, GoogleSettings.RevokeEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshToken }),
            };
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    internal static Uri AuthorizeUri(string clientId, string redirect, string challenge, string state)
    {
        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirect,
            ["response_type"] = "code",
            ["scope"] = string.Join(' ', GoogleSettings.Scopes),
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            // A grant that lasts (not only an hour), and the consent screen every time so a reconnect always returns a new grant.
            ["access_type"] = "offline",
            ["prompt"] = "consent",
        };
        return new Uri(GoogleSettings.AuthorizeEndpoint + "?" + string.Join('&', query.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value))));
    }

    /// <summary>
    /// Waits for the browser's redirect and answers it with a short page. A request without the right state (a stray request, the
    /// favicon) is answered and ignored, so only Google's redirect for THIS attempt can finish it.
    /// </summary>
    internal static async Task<string> ReceiveCodeAsync(TcpListener listener, string state, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            await using var stream = client.GetStream();
            var target = await ReadRequestTargetAsync(stream, cancellationToken).ConfigureAwait(false);
            var query = target is null ? new Dictionary<string, string>() : Query(target);
            if (query.GetValueOrDefault("state") != state)
            {
                await RespondAsync(stream, 404, "Not found.", cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (query.GetValueOrDefault("error") is { Length: > 0 } error)
            {
                await RespondAsync(stream, 200, "OMI was not connected to Google. You can close this tab.", cancellationToken).ConfigureAwait(false);
                throw new GoogleException(error == "access_denied" ? "Google access was not allowed." : "Google did not connect (" + Safe(error) + ").");
            }

            if (query.GetValueOrDefault("code") is { Length: > 0 } code)
            {
                await RespondAsync(stream, 200, "OMI is connected to your Google account. You can close this tab and go back to OMI.", cancellationToken).ConfigureAwait(false);
                return code;
            }

            await RespondAsync(stream, 400, "Missing code.", cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<GoogleConnection> ExchangeAsync(
        string clientId, string clientSecret, HttpClient http, string code, string redirect, string verifier, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GoogleSettings.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = code,
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["redirect_uri"] = redirect,
                ["grant_type"] = "authorization_code",
                ["code_verifier"] = verifier,
            }),
        };
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            throw new GoogleException("Google could not be reached (no connection?).");
        }

        using (response)
        {
            using var body = await GoogleAccount.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || body is null)
            {
                throw new GoogleException(body?.RootElement.TryGetProperty("error", out var error) == true && error.GetString() == "invalid_client"
                    ? "Google did not accept the client ID or secret. Check them in Settings (an OAuth client of type Desktop app)."
                    : $"Google did not finish connecting (HTTP {(int)response.StatusCode}).");
            }

            var root = body.RootElement;
            var refresh = root.TryGetProperty("refresh_token", out var token) ? token.GetString() : null;
            if (string.IsNullOrEmpty(refresh))
            {
                throw new GoogleException("Google returned no lasting grant. Remove OMI's access in your Google account settings, then connect again.");
            }

            var scopes = root.TryGetProperty("scope", out var scope) ? scope.GetString() ?? string.Empty : string.Join(' ', GoogleSettings.Scopes);
            string? account = null;
            if (root.TryGetProperty("access_token", out var access) && access.GetString() is { Length: > 0 } accessToken
                && scopes.Split(' ').Contains(GoogleSettings.MailReadScope, StringComparer.Ordinal))
            {
                account = await MailboxAsync(http, accessToken, cancellationToken).ConfigureAwait(false);
            }

            return new GoogleConnection(refresh, account, scopes);
        }
    }

    private static async Task<string?> MailboxAsync(HttpClient http, string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://gmail.googleapis.com/gmail/v1/users/me/profile");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            using var body = await GoogleAccount.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode && body?.RootElement.TryGetProperty("emailAddress", out var address) == true ? address.GetString() : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    // The request line of one HTTP request ("GET /?code=...&state=... HTTP/1.1"), or null when it is not one.
    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            read += count;
            if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        var line = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0].Split(' ');
        return line.Length == 3 && line[0] == "GET" && line[1].StartsWith('/') ? line[1] : null;
    }

    private static Dictionary<string, string> Query(string target)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var mark = target.IndexOf('?', StringComparison.Ordinal);
        if (mark < 0)
        {
            return values;
        }

        foreach (var pair in target[(mark + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var name = Uri.UnescapeDataString((equals < 0 ? pair : pair[..equals]).Replace('+', ' '));
            var value = equals < 0 ? string.Empty : Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' '));
            values.TryAdd(name, value);
        }

        return values;
    }

    private static async Task RespondAsync(NetworkStream stream, int status, string message, CancellationToken cancellationToken)
    {
        var html = "<!doctype html><html><head><meta charset=\"utf-8\"><title>OMI</title></head>"
            + "<body style=\"font-family:Segoe UI,sans-serif;background:#0b0f14;color:#e6edf3;padding:48px\"><h2>OMI</h2><p>"
            + WebUtility.HtmlEncode(message) + "</p></body></html>";
        var body = Encoding.UTF8.GetBytes(html);
        var reason = status switch { 200 => "OK", 400 => "Bad Request", _ => "Not Found" };
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The browser went away; the result does not depend on it.
        }
    }

    private static string Safe(string text) => new([.. text.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-').Take(40)]);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
