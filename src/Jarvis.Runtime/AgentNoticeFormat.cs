using Jarvis.Agents;
using Jarvis.Brain;

namespace Jarvis.Runtime;

/// <summary>How an agent run's notice reaches the owner. Origin only decides delivery: a run started from Telegram (or by a schedule) is reported there; every client also gets the run list over IPC.</summary>
public static class AgentNoticeFormat
{
    private const string AnswerHint = "\n(جاوب المهمة: ... / answer the task: ...)";

    /// <summary>The Telegram message for a notice, or null when the notice is not for Telegram.</summary>
    public static string? ToTelegram(AgentNotice notice) =>
        notice.Origin is CommandOrigin.Telegram or CommandOrigin.Scheduled
            ? $"🤖 #{notice.Ref}: {notice.Text}{(notice.Status == RunStatus.WaitingInput ? AnswerHint : string.Empty)}"
            : null;
}
