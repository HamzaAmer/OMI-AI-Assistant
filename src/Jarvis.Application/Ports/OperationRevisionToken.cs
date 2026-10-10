namespace Jarvis.Application.Ports;

/// <summary>
/// An opaque marker of the revision of a stored Operation, issued by an Operation Repository and handed back to it unchanged to
/// detect stale or concurrent updates. Like <see cref="StateRevisionToken"/> it exposes no representation and chooses no format;
/// a repository implementation supplies its own concrete token type. Core never sees it.
/// </summary>
public abstract class OperationRevisionToken
{
    /// <summary>For repository implementations to derive their own concrete token.</summary>
    protected OperationRevisionToken()
    {
    }
}
