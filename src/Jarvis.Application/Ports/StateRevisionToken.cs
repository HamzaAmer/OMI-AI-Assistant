namespace Jarvis.Application.Ports;

/// <summary>
/// An opaque marker of the revision of a stored Task, issued by a Task Repository and handed back to it unchanged to detect
/// stale or concurrent updates. It exposes no representation: no value, format or comparison is defined here, and a repository
/// implementation supplies its own concrete token type. The application layer only carries a token back to the repository
/// that issued it. Core state carries no revision, and Core never sees, generates, interprets or increments a token.
/// </summary>
public abstract class StateRevisionToken
{
    /// <summary>For repository implementations to derive their own concrete token.</summary>
    protected StateRevisionToken()
    {
    }
}