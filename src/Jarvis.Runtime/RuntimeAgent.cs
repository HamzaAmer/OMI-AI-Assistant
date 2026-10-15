using Jarvis.Brain;
using Jarvis.Intelligence;
using Jarvis.Memory;
using Jarvis.Scheduling;

namespace Jarvis.Runtime;

/// <summary>
/// What the personal agent may see of the rest of the runtime: upcoming schedules and stored facts (read only), and the one write it
/// is allowed, cancelling a reminder the owner explicitly linked to a follow-up that was just resolved. It has no handle on any
/// capability, policy or approval.
/// </summary>
public sealed class RuntimeAgentEnvironment(SchedulerService scheduler) : IAgentEnvironment
{
    public Func<PersonalMemory?> Memory { get; set; } = () => null;

    public IReadOnlyList<UpcomingItem> Upcoming(int max)
    {
        var now = scheduler.Clock.GetUtcNow();
        return [.. scheduler.List(includeFinished: false)
            .Where(t => t.Status == ScheduleStatus.Active && t.NextOccurrenceUtc is not null)
            .OrderBy(t => t.NextOccurrenceUtc)
            .Take(max)
            .Select(t => new UpcomingItem(
                t.Ref, t.Title, t.NextOccurrenceUtc!.Value,
                ScheduleResolver.DescribeWhen(t, Recurrence.ResolveZone(t.TimeZoneId), now, arabic: true),
                ScheduleResolver.DescribeWhen(t, Recurrence.ResolveZone(t.TimeZoneId), now, arabic: false)))];
    }

    public IReadOnlyList<MemoryFact> Facts() =>
        Memory() is { } memory ? [.. memory.List().Select(r => new MemoryFact(r.Key, r.Value))] : [];

    public bool CancelSchedule(int scheduleRef) =>
        scheduler.Find(scheduleRef) is { } task && scheduler.Cancel(task.Id) is not null;
}

/// <summary>Links a new reminder to the current focus project (only if there is one).</summary>
public sealed class FocusScheduleLinker(PersonalAgent agent) : IScheduleLinker
{
    public string? LinkToFocus(int scheduleRef) => agent.LinkScheduleToFocus(scheduleRef);
}

/// <summary>Gives the Brain the bounded working context as tagged data.</summary>
public sealed class AgentContextAdapter(PersonalAgent agent) : IAgentContextSource
{
    public string? ContextFor(string request) => agent.ContextFor(request);
}