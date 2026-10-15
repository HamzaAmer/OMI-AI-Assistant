using System.Text;

namespace Jarvis.Intelligence;

/// <summary>Any stored agent record: a stable id, a short number the owner can say, and an optimistic-concurrency version.</summary>
public interface IAgentEntity
{
    string Id { get; }

    int Ref { get; }

    int Version { get; }
}

public enum ProjectStatus
{
    Active,
    Paused,
    Completed,
}

public enum GoalStatus
{
    Active,
    Paused,
    Completed,
    Cancelled,
}

public enum LoopStatus
{
    Open,
    Waiting,
    Blocked,
    Resolved,
    Cancelled,
}

public enum MilestoneStatus
{
    Planned,
    Current,
    Completed,
}

/// <summary>An ongoing body of work. It references memory and schedules; it does not copy them.</summary>
public sealed record Project : IAgentEntity
{
    public required string Id { get; init; }

    public required int Ref { get; init; }

    public string Owner { get; init; } = "owner";

    public required string Name { get; init; }

    public string Summary { get; init; } = string.Empty;

    public ProjectStatus Status { get; init; } = ProjectStatus.Active;

    /// <summary>1 (highest) to 5 (lowest).</summary>
    public int Priority { get; init; } = 3;

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset LastActivityAt { get; init; }

    public string? NextAction { get; init; }

    public List<string> LinkedGoalIds { get; init; } = [];

    public List<int> LinkedScheduleRefs { get; init; } = [];

    public List<string> Notes { get; init; } = [];

    public int Version { get; init; } = 1;
}

/// <summary>An intended outcome.</summary>
public sealed record Goal : IAgentEntity
{
    public required string Id { get; init; }

    public required int Ref { get; init; }

    public string Owner { get; init; } = "owner";

    public required string Title { get; init; }

    public string Description { get; init; } = string.Empty;

    public GoalStatus Status { get; init; } = GoalStatus.Active;

    public int Priority { get; init; } = 3;

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public DateTimeOffset? TargetDate { get; init; }

    public string? ProjectId { get; init; }

    public List<int> LinkedScheduleRefs { get; init; } = [];

    public string ProgressNote { get; init; } = string.Empty;

    public string Source { get; init; } = "owner";

    public int Version { get; init; } = 1;
}

/// <summary>An unfinished follow-up.</summary>
public sealed record OpenLoop : IAgentEntity
{
    public required string Id { get; init; }

    public required int Ref { get; init; }

    public string Owner { get; init; } = "owner";

    public required string Title { get; init; }

    public string Description { get; init; } = string.Empty;

    public LoopStatus Status { get; init; } = LoopStatus.Open;

    public int Priority { get; init; } = 3;

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? DueAt { get; init; }

    public string? ProjectId { get; init; }

    public string? GoalId { get; init; }

    /// <summary>A schedule (reminder) the owner explicitly linked; resolving the loop cancels it.</summary>
    public int? ScheduleRef { get; init; }

    public string Source { get; init; } = "owner";

    public DateTimeOffset LastTouchedAt { get; init; }

    public string Resolution { get; init; } = string.Empty;

    public int Version { get; init; } = 1;
}

/// <summary>A recurring personal pattern. It never executes anything; it may point at a schedule.</summary>
public sealed record Routine : IAgentEntity
{
    public required string Id { get; init; }

    public required int Ref { get; init; }

    public required string Title { get; init; }

    /// <summary>Expected days between completions (1 = daily, 7 = weekly, 30 = monthly).</summary>
    public int CadenceDays { get; init; } = 1;

    public int? ScheduleRef { get; init; }

    public string? ProjectId { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? LastCompletedAt { get; init; }

    public bool Paused { get; init; }

    public int Version { get; init; } = 1;
}

public sealed record Milestone : IAgentEntity
{
    public required string Id { get; init; }

    public required int Ref { get; init; }

    public required string ProjectId { get; init; }

    public required string Title { get; init; }

    public MilestoneStatus Status { get; init; } = MilestoneStatus.Planned;

    public int Order { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public int Version { get; init; } = 1;
}

/// <summary>What was surfaced to the owner and when, so the same notice is not repeated.</summary>
public sealed record SuggestionRecord : IAgentEntity
{
    public required string Id { get; init; }

    public int Ref { get; init; }

    /// <summary>Stable key of the condition ("overdue:{loopId}").</summary>
    public required string Key { get; init; }

    public string Kind { get; init; } = string.Empty;

    public DateTimeOffset FirstRaisedAt { get; init; }

    public DateTimeOffset? LastSurfacedAt { get; init; }

    public int Count { get; init; }

    /// <summary>The condition no longer holds (the item was resolved): it is never surfaced again.</summary>
    public bool Resolved { get; init; }

    public int Version { get; init; } = 1;
}

/// <summary>One thing JARVIS wants to tell the owner, with the deterministic reasons it was chosen.</summary>
public sealed record AgentSuggestion(string Key, string Kind, string Arabic, string English, int Score);

/// <summary>An upcoming schedule as the intelligence layer sees it (the scheduler owns the real one).</summary>
public sealed record UpcomingItem(int Ref, string Title, DateTimeOffset AtUtc, string WhenArabic, string WhenEnglish);

/// <summary>One stored personal fact (key and value only).</summary>
public sealed record MemoryFact(string Key, string Value);

/// <summary>What the intelligence layer needs from the rest of the runtime. Read-only data, plus cancelling an explicitly linked reminder.</summary>
public interface IAgentEnvironment
{
    IReadOnlyList<UpcomingItem> Upcoming(int max);

    IReadOnlyList<MemoryFact> Facts();

    /// <summary>Cancels a schedule the owner explicitly linked to a follow-up. False if it is unknown or already finished.</summary>
    bool CancelSchedule(int scheduleRef);
}

public enum AgentEventKind
{
    ProjectCreated,
    ProjectUpdated,
    FocusChanged,
    GoalCreated,
    GoalCompleted,
    OpenLoopCreated,
    OpenLoopResolved,
    MilestoneCompleted,
    RoutineUpdated,
    SuggestionRaised,
}

public sealed record AgentEvent(AgentEventKind Kind, string Title);

/// <summary>Collapses text to a comparison form: lower case, Arabic letter variants folded, diacritics and tatweel removed.</summary>
public static class AgentText
{
    public static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            var c = char.ToLowerInvariant(raw);
            if ((int)c is >= 0x064B and <= 0x065F or 0x0640 or 0x0670)
            {
                continue;
            }

            builder.Append(c switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ى' => 'ي',
                'ة' => 'ه',
                'ؤ' => 'و',
                'ئ' => 'ي',
                >= '٠' and <= '٩' => (char)('0' + (c - '٠')),
                _ => c,
            });
        }

        return builder.ToString().Trim();
    }

    public static IReadOnlyList<string> Tokens(string? text)
    {
        var folded = Fold(text);
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var c in folded)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(c);
                continue;
            }

            Flush();
        }

        Flush();
        return words;

        void Flush()
        {
            if (current.Length >= 2 && !Stop.Contains(current.ToString()))
            {
                words.Add(current.ToString());
            }

            current.Clear();
        }
    }

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "that", "this", "what", "from", "are", "was", "has", "have", "can", "you", "about", "into",
        "في", "من", "الي", "على", "عن", "هو", "هي", "شن", "ما", "هذا", "هذه", "ال", "مع", "يا", "لا", "تم", "كل",
    };

    /// <summary>Removes control characters and markup-looking characters and clips: stored text is data and is shown, never interpreted.</summary>
    public static string Sanitize(string? text, int max = 120)
    {
        var builder = new StringBuilder();
        foreach (var c in text ?? string.Empty)
        {
            if (char.IsControl(c))
            {
                builder.Append(' ');
            }
            else if (c is '<' or '>' or '`')
            {
                builder.Append('\'');
            }
            else
            {
                builder.Append(c);
            }
        }

        var clean = System.Text.RegularExpressions.Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
        return clean.Length <= max ? clean : clean[..max].TrimEnd() + "…";
    }
}