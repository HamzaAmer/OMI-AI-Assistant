using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Omi.Infrastructure.Runtime;

namespace Omi.Infrastructure.Google;

/// <summary>
/// A Google request that could not be done. The message is safe to show the owner (never a token, never a response body).
/// <see cref="Reconnect"/> is true when only connecting Google again in Settings can fix it (access expired or revoked).
/// </summary>
public sealed class GoogleException(string message, bool reconnect = false) : Exception(message)
{
    public bool Reconnect { get; } = reconnect;
}

/// <summary>The names OMI keeps the Google connection under (in the encrypted owner settings) and the fixed Google endpoints.</summary>
public static class GoogleSettings
{
    public const string ClientId = "OMI_GOOGLE_CLIENT_ID";
    public const string ClientSecret = "OMI_GOOGLE_CLIENT_SECRET";
    public const string RefreshToken = "OMI_GOOGLE_REFRESH_TOKEN";
    public const string Account = "OMI_GOOGLE_ACCOUNT";
    public const string GrantedScopes = "OMI_GOOGLE_SCOPES";

    public const string CalendarScope = "https://www.googleapis.com/auth/calendar.events";
    public const string MailReadScope = "https://www.googleapis.com/auth/gmail.readonly";
    public const string MailSendScope = "https://www.googleapis.com/auth/gmail.send";

    /// <summary>Exactly what OMI asks for: the owner's calendar events (read and add), reading mail, and sending mail. No contacts, no Drive.</summary>
    public static readonly string[] Scopes = [CalendarScope, MailReadScope, MailSendScope];

    public const string AuthorizeEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string RevokeEndpoint = "https://oauth2.googleapis.com/revoke";

    public const string NotConnected = "Google is not connected. The owner connects it on the Settings page (Google: Connect).";
}

/// <summary>The owner's Google app (client) and, once connected, the long-lived grant and which account and scopes it covers.</summary>
public sealed record GoogleCredentials(string ClientId, string ClientSecret, string? RefreshToken, string? Account, string? Scopes)
{
    public bool IsConnected => ClientId.Length > 0 && RefreshToken is { Length: > 0 };

    public bool Allows(string scope) =>
        IsConnected && (Scopes is not { Length: > 0 } granted || granted.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(scope, StringComparer.Ordinal));

    /// <summary>
    /// The current values, read fresh each time: the Settings page may connect or disconnect Google while the runtime runs, so nothing
    /// here needs a restart. Saved values win; the client id and secret may also come from the environment.
    /// </summary>
    public static GoogleCredentials? Load(string dataDirectory, Func<string, string?> env)
    {
        var saved = OwnerSettings.Load(dataDirectory);
        string? Value(string name) => saved.TryGetValue(name, out var value) ? value : env(name) is { Length: > 0 } fromEnvironment ? fromEnvironment.Trim() : null;
        return Value(GoogleSettings.ClientId) is { } id && Value(GoogleSettings.ClientSecret) is { } secret
            ? new GoogleCredentials(id, secret, saved.GetValueOrDefault(GoogleSettings.RefreshToken), saved.GetValueOrDefault(GoogleSettings.Account), saved.GetValueOrDefault(GoogleSettings.GrantedScopes))
            : null;
    }
}

/// <summary>
/// The access side of the owner's Google connection: turns the stored grant into a short-lived access token when one is needed and
/// reuses it until shortly before it expires. Tokens are kept in memory only and are never logged or shown.
/// </summary>
public sealed class GoogleAccount(Func<GoogleCredentials?> credentials, HttpClient http, TimeProvider? time = null)
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    // The settings file is read again after this long: a connect or disconnect on the Settings page is seen within seconds, without
    // decrypting the file several times for every request.
    private const long CredentialsReuseMilliseconds = 5_000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _credentialsGate = new();
    private string? _accessToken;
    private string? _grant;
    private DateTimeOffset _expiresAt;
    private GoogleCredentials? _credentials;
    private long _credentialsReadAt = long.MinValue;

    public GoogleCredentials? Credentials => Current();

    public bool IsConnected => Current() is { IsConnected: true };

    /// <summary>The connected account's address, as Google reported it when the owner connected (null when unknown or not connected).</summary>
    public string? AccountName => Current() is { IsConnected: true, Account: { Length: > 0 } account } ? account : null;

    public bool Allows(string scope) => Current()?.Allows(scope) == true;

    private GoogleCredentials? Current()
    {
        lock (_credentialsGate)
        {
            var now = Environment.TickCount64;
            if (_credentialsReadAt == long.MinValue || now - _credentialsReadAt >= CredentialsReuseMilliseconds)
            {
                _credentials = credentials();
                _credentialsReadAt = now;
            }

            return _credentials;
        }
    }

    /// <summary>Drops the cached access token (after Google refused it), so the next request gets a fresh one.</summary>
    public void Forget()
    {
        _accessToken = null;
    }

    public async Task<string> AccessTokenAsync(CancellationToken cancellationToken)
    {
        if (Current() is not { IsConnected: true } current)
        {
            throw new GoogleException(GoogleSettings.NotConnected, reconnect: true);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A token belongs to one grant: after a reconnect (perhaps another account) the old one is never reused.
            if (_accessToken is { } cached && _grant == current.RefreshToken && _time.GetUtcNow() < _expiresAt - Margin)
            {
                return cached;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, GoogleSettings.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = current.ClientId,
                    ["client_secret"] = current.ClientSecret,
                    ["refresh_token"] = current.RefreshToken!,
                    ["grant_type"] = "refresh_token",
                }),
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            using var response = await SendAsync(request, timeout.Token, cancellationToken).ConfigureAwait(false);
            using var body = await ReadJsonAsync(response, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var error = body?.RootElement.TryGetProperty("error", out var code) == true ? code.GetString() : null;
                throw error is "invalid_grant" or "unauthorized_client" or "invalid_client"
                    ? new GoogleException("Google access ended (expired or revoked). The owner connects Google again on the Settings page.", reconnect: true)
                    : new GoogleException($"Google sign-in did not answer normally (HTTP {(int)response.StatusCode}).");
            }

            var root = body!.RootElement;
            var token = root.TryGetProperty("access_token", out var access) ? access.GetString() : null;
            if (string.IsNullOrEmpty(token))
            {
                throw new GoogleException("Google sign-in returned no access token.");
            }

            var lifetime = root.TryGetProperty("expires_in", out var seconds) && seconds.TryGetInt32(out var s) ? TimeSpan.FromSeconds(s) : TimeSpan.FromMinutes(30);
            _accessToken = token;
            _grant = current.RefreshToken;
            _expiresAt = _time.GetUtcNow() + lifetime;
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Adds the access token to <paramref name="request"/>.</summary>
    public async Task AuthorizeAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(cancellationToken).ConfigureAwait(false));

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken timeout, CancellationToken caller)
    {
        try
        {
            return await http.SendAsync(request, timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new GoogleException("Google did not answer in time.");
        }
        catch (HttpRequestException)
        {
            throw new GoogleException("Google could not be reached (no connection?).");
        }
    }

    internal static async Task<JsonDocument?> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return text.Length == 0 ? null : JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool IsAuthFailure(HttpStatusCode status) => status == HttpStatusCode.Unauthorized;
}
