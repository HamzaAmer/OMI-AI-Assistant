namespace Jarvis.Brain;

/// <summary>
/// A read-only view of what the Brain is doing, for presentation layers (the desktop shell). It cannot change a decision: the Brain
/// reports lifecycle moments and carries on. Every method is optional, and a failing observer never affects a command.
/// </summary>
public interface IBrainObserver
{
    /// <summary>A command (one owner request) was accepted and started. <paramref name="origin"/> is where it came from, or null.</summary>
    void CommandStarted(string commandId, string text, string? origin)
    {
    }

    /// <summary>The model is being asked (a thinking step).</summary>
    void Thinking(string commandId)
    {
    }

    /// <summary>A tool is about to be handled. <paramref name="description"/> is the plain description the owner would see.</summary>
    void ToolStarted(string commandId, string tool, string description, ToolSafety safety)
    {
    }

    /// <summary>A tool finished, with the result exactly as the model received it.</summary>
    void ToolFinished(string commandId, string tool, string description, bool success, string content)
    {
    }

    /// <summary>The command ended with this reply.</summary>
    void CommandFinished(string commandId, BrainReply reply)
    {
    }
}

/// <summary>
/// Where the command being handled came from ("desktop", "telegram"...). It flows with the asynchronous execution of the command, so a
/// layer below the Brain can answer differently per origin (a screenshot is shown on the desktop but sent over Telegram) without the
/// origin being passed around.
/// </summary>
public static class CommandOrigin
{
    public const string Desktop = "desktop";

    public const string Telegram = "telegram";

    /// <summary>A command spoken to JARVIS (the voice runtime): it runs through the same Brain, scheduler and approvals as the rest.</summary>
    public const string Voice = "voice";

    /// <summary>A command the runtime started itself because a schedule became due (never typed by the owner at that moment).</summary>
    public const string Scheduled = "scheduled";

    private static readonly AsyncLocal<string?> Value = new();

    public static string? Current => Value.Value;

    public static IDisposable Begin(string origin)
    {
        var previous = Value.Value;
        Value.Value = origin;
        return new Scope(previous);
    }

    private sealed class Scope(string? previous) : IDisposable
    {
        public void Dispose() => Value.Value = previous;
    }
}
