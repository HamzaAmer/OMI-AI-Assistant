using Windows.Media.Control;

namespace Jarvis.Infrastructure.Control;

/// <summary>
/// Media control through the Windows System Media Transport Controls: the same sessions the volume flyout and media keys use. It lists
/// the sessions with what is playing and sends play, pause, toggle, next, previous or stop to one of them. It does not read audio, does
/// not open files and does not know any player's own protocol.
/// </summary>
public sealed class MediaBackend(ControlRefs refs) : IControlBackend
{
    public ControlDomain Domain => ControlDomain.Media;

    public async Task<ControlRead> ReadAsync(string view, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        if (view is not ("sessions" or "current"))
        {
            return ControlRead.Fail("Unknown media view.");
        }

        GlobalSystemMediaTransportControlsSessionManager manager;
        try
        {
            manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(cancellationToken);
        }
        catch (Exception failure) when (failure is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return ControlRead.Fail("Windows media sessions aren't available right now.");
        }

        var current = manager.GetCurrentSession()?.SourceAppUserModelId;
        var sessions = new List<object>();
        foreach (var session in manager.GetSessions())
        {
            var describe = await DescribeAsync(session, current, cancellationToken);
            sessions.Add(describe);
        }

        return view == "current"
            ? ControlRead.Ok(new { playing = sessions.Count > 0, session = sessions.FirstOrDefault(s => ((SessionInfo)s).Current) ?? sessions.FirstOrDefault() })
            : ControlRead.Ok(new { count = sessions.Count, sessions });
    }

    private async Task<SessionInfo> DescribeAsync(GlobalSystemMediaTransportControlsSession session, string? current, CancellationToken cancellationToken)
    {
        string? title = null;
        string? artist = null;
        try
        {
            var properties = await session.TryGetMediaPropertiesAsync().AsTask(cancellationToken);
            title = properties.Title;
            artist = properties.Artist;
        }
        catch (Exception failure) when (failure is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
        }

        var status = session.GetPlaybackInfo()?.PlaybackStatus.ToString().ToLowerInvariant() ?? "unknown";
        var app = session.SourceAppUserModelId;
        return new SessionInfo(
            refs.Issue("m", app), FriendlyApp(app), string.IsNullOrWhiteSpace(title) ? null : title, string.IsNullOrWhiteSpace(artist) ? null : artist, status,
            string.Equals(app, current, StringComparison.Ordinal));
    }

    private sealed record SessionInfo(string Id, string App, string? Title, string? Artist, string Status, bool Current);

    /// <summary>"Spotify.exe" or "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify" to a readable name.</summary>
    internal static string FriendlyApp(string appUserModelId)
    {
        var name = appUserModelId;
        var bang = name.LastIndexOf('!');
        if (bang >= 0 && bang + 1 < name.Length)
        {
            name = name[(bang + 1)..];
        }

        name = name.Replace(".exe", string.Empty, StringComparison.OrdinalIgnoreCase);
        var underscore = name.IndexOf('_');
        if (underscore > 0)
        {
            name = name[..underscore];
        }

        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot + 1 < name.Length ? name[(dot + 1)..] : name;
    }

    public async Task<ControlResult> ExecuteAsync(ControlAction action, CancellationToken cancellationToken)
    {
        if (action.Domain != ControlDomain.Media)
        {
            return ControlResult.Fail("Unsupported media action.");
        }

        GlobalSystemMediaTransportControlsSessionManager manager;
        try
        {
            manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(cancellationToken);
        }
        catch (Exception failure) when (failure is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return ControlResult.Fail("Windows media sessions aren't available right now.");
        }

        GlobalSystemMediaTransportControlsSession? session;
        if (action.Argument(0).Length == 0)
        {
            session = manager.GetCurrentSession();
        }
        else
        {
            var app = refs.Resolve(action.Argument(0), "m");
            session = app is null ? null : manager.GetSessions().FirstOrDefault(s => string.Equals(s.SourceAppUserModelId, app, StringComparison.Ordinal));
        }

        if (session is null)
        {
            return ControlResult.Fail("Nothing is playing right now (no media session).");
        }

        var accepted = action.Operation switch
        {
            "play" => await session.TryPlayAsync().AsTask(cancellationToken),
            "pause" => await session.TryPauseAsync().AsTask(cancellationToken),
            "toggle" => await session.TryTogglePlayPauseAsync().AsTask(cancellationToken),
            "next" => await session.TrySkipNextAsync().AsTask(cancellationToken),
            "previous" => await session.TrySkipPreviousAsync().AsTask(cancellationToken),
            "stop" => await session.TryStopAsync().AsTask(cancellationToken),
            _ => false,
        };
        if (!accepted)
        {
            return ControlResult.Fail("The player did not accept that command.");
        }

        var info = await DescribeAsync(session, session.SourceAppUserModelId, cancellationToken);
        return ControlResult.Ok($"{info.App}: {info.Status}" + (info.Title is null ? string.Empty : $" — {info.Title}"), new { app = info.App, status = info.Status, title = info.Title, artist = info.Artist });
    }
}
