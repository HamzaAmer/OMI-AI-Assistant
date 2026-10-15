using System.Globalization;
using System.Text.Json;
using Jarvis.Scheduling;

namespace Jarvis.Brain;

/// <summary>
/// The scheduling tool surface the Brain (and so Desktop and Telegram) uses. It is a thin layer over the runtime's one
/// <see cref="SchedulerService"/>; the model never sees these tools (hidden), they are reached by the deterministic local router.
/// A reminder only notifies. A command schedule needs the owner's approval to be created, and every future occurrence still passes
/// the current policy and approvals on its own: nothing here stores an approval.
/// </summary>
public static class ScheduleTools
{
    public const string Create = "schedule_create";
    public const string List = "schedule_list";
    public const string Change = "schedule_change";
    public const string Timezone = "schedule_timezone";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static IReadOnlyList<ToolDefinition> CreateAll(SchedulerService scheduler, IScheduleLinker? linker = null)
    {
        ArgumentNullException.ThrowIfNull(scheduler);

        object Shape(ScheduledTask task)
        {
            var zone = Recurrence.ResolveZone(task.TimeZoneId);
            var now = scheduler.Clock.GetUtcNow();
            var last = scheduler.History(task.Id, 1).FirstOrDefault();
            return new
            {
                @ref = task.Ref,
                title = task.Title,
                action = task.Action == ScheduleAction.Reminder ? "reminder" : "command",
                status = task.Status.ToString().ToLowerInvariant(),
                kind = task.Definition.Kind.ToString().ToLowerInvariant(),
                whenAr = ScheduleResolver.DescribeWhen(task, zone, now, arabic: true),
                whenEn = ScheduleResolver.DescribeWhen(task, zone, now, arabic: false),
                next = task.NextOccurrenceUtc?.ToString("o", CultureInfo.InvariantCulture),
                last = last is null ? null : new { status = last.Status.ToString().ToLowerInvariant(), at = last.ScheduledForUtc.ToString("o", CultureInfo.InvariantCulture), late = last.Late },
            };
        }

        ScheduledTask? Resolve(ToolArguments args)
        {
            if (args.GetInt("ref") is { } reference)
            {
                return scheduler.Find(reference);
            }

            if (args.GetString("query") is { Length: > 0 } query)
            {
                var folded = ScheduleParser.Fold(query).Trim();
                var hits = scheduler.List(includeFinished: true).Where(t => ScheduleParser.Fold(t.Title).Contains(folded, StringComparison.Ordinal)).ToList();
                var active = hits.Where(t => t.Status is ScheduleStatus.Active or ScheduleStatus.Paused).ToList();
                var pool = active.Count > 0 ? active : hits;
                return pool.Count == 1 ? pool[0] : null;
            }

            return null;
        }

        ScheduleParse Parsed(ToolArguments args) => ScheduleParser.Parse(args.GetString("text"));

        return
        [
            new ToolDefinition(
                Create,
                "Create a reminder or a scheduled command from the owner's words. Local routing only.",
                [new ToolParameter("text", "The owner's scheduling sentence.", ToolParameterKind.String, true, 400)],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    switch (Parsed(args))
                    {
                        case ScheduleParse.Clarify clarify:
                            return Task.FromResult(ToolResult.Ok(new { status = "clarify", ar = clarify.Arabic, en = clarify.English }));
                        case ScheduleParse.Parsed parsed:
                            var action = parsed.RemindVerb ? ScheduleAction.Reminder : ScheduleAction.Command;
                            if (action == ScheduleAction.Command && !CanRunLocally(parsed.Body))
                            {
                                return Task.FromResult(ToolResult.Error(
                                    "I can schedule reminders, or commands I understand directly. Say \"remind me ...\" for a reminder."));
                            }

                            var task = scheduler.Create(new SchedulerService.CreateRequest(
                                parsed.Body, parsed.Body, action, parsed.Spec, CommandOrigin.Current ?? "local"));
                            if (task is null)
                            {
                                return Task.FromResult(ToolResult.Error("That time has already passed or cannot be scheduled. Give a time in the future."));
                            }

                            // With a current focus the reminder is grouped under that project; otherwise nothing is guessed.
                            var linkedTo = linker?.LinkToFocus(task.Ref);
                            return Task.FromResult(ToolResult.Ok(new { status = "created", task = Shape(task), project = linkedTo }));
                        default:
                            return Task.FromResult(ToolResult.Error("That is not a scheduling request I understand."));
                    }
                },
                args => Parsed(args) is ScheduleParse.Parsed { RemindVerb: false } p ? $"Schedule a command: {Clip(p.Body)}" : "Create a reminder",
                // A command the router cannot run is refused here, before anyone is asked to approve it.
                (args, _) => Task.FromResult<ToolResult?>(Parsed(args) is ScheduleParse.Parsed { RemindVerb: false } p && !CanRunLocally(p.Body)
                    ? ToolResult.Error("I can schedule reminders, or commands I understand directly. Say \"remind me ...\" for a reminder.")
                    : null),
                // A reminder only notifies; creating a schedule that RUNS something is consequential and asks the owner.
                args => Parsed(args) is ScheduleParse.Parsed { RemindVerb: true } || Parsed(args) is ScheduleParse.Clarify
                    ? ToolSafety.LowRiskAction
                    : ToolSafety.ReversibleAction) { HiddenFromModel = true },

            new ToolDefinition(
                List,
                "List the owner's reminders and scheduled commands, or show one with its recent occurrences.",
                [new ToolParameter("ref", "A schedule number.", ToolParameterKind.Integer, false, 0, 1, 100_000), new ToolParameter("all", "yes to include finished ones.", ToolParameterKind.String, false, 5)],
                ToolSafety.ReadOnlySafe,
                (args, _) =>
                {
                    if (args.GetInt("ref") is { } reference)
                    {
                        if (scheduler.Find(reference) is not { } one)
                        {
                            return Task.FromResult(ToolResult.Error("There is no schedule with that number."));
                        }

                        var history = scheduler.History(one.Id, 5).Select(o => new
                        {
                            at = o.ScheduledForUtc.ToString("o", CultureInfo.InvariantCulture),
                            status = o.Status.ToString().ToLowerInvariant(),
                            late = o.Late,
                            detail = o.Detail,
                        });
                        return Task.FromResult(ToolResult.Ok(new { status = "detail", task = Shape(one), history }));
                    }

                    var items = scheduler.List(args.GetString("all") is "yes").Take(25).Select(Shape).ToList();
                    return Task.FromResult(ToolResult.Ok(new { status = "list", items }));
                },
                _ => "List reminders") { HiddenFromModel = true },

            new ToolDefinition(
                Change,
                "Pause, resume, cancel, run now, delete or re-time one schedule (by number, or by title words).",
                [
                    new ToolParameter("action", "pause, resume, cancel, run_now, delete or edit.", ToolParameterKind.String, true, 10),
                    new ToolParameter("ref", "The schedule number.", ToolParameterKind.Integer, false, 0, 1, 100_000),
                    new ToolParameter("query", "Words of the schedule title.", ToolParameterKind.String, false, 80),
                    new ToolParameter("text", "For edit: the new time expression.", ToolParameterKind.String, false, 200),
                ],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    if (Resolve(args) is not { } task)
                    {
                        return Task.FromResult(ToolResult.Error(args.GetInt("ref") is null && args.GetString("query") is null
                            ? "Which one? Say its number, for example: cancel reminder 2."
                            : "I could not find exactly one schedule matching that. Say its number."));
                    }

                    ScheduledTask? result;
                    var verb = args.GetString("action") ?? string.Empty;
                    switch (verb)
                    {
                        case "pause":
                            result = scheduler.Pause(task.Id);
                            break;
                        case "resume":
                            result = scheduler.Resume(task.Id);
                            break;
                        case "cancel":
                            result = scheduler.Cancel(task.Id);
                            break;
                        case "delete":
                            return Task.FromResult(scheduler.Delete(task.Id)
                                ? ToolResult.Ok(new { status = "deleted", task = Shape(task) })
                                : ToolResult.Error("Only a finished or cancelled schedule can be deleted."));
                        case "run_now":
                            return Task.FromResult(scheduler.RunNow(task.Id) is null
                                ? ToolResult.Error("That schedule cannot be run now.")
                                : ToolResult.Ok(new { status = "ran", task = Shape(task) }));
                        case "edit":
                            if (ScheduleParser.Parse("remind me x " + (args.GetString("text") ?? string.Empty)) is not ScheduleParse.Parsed edit)
                            {
                                return Task.FromResult(ToolResult.Error("I did not understand the new time. Say it like: every day at 9 AM."));
                            }

                            result = scheduler.Edit(task.Id, edit.Spec);
                            break;
                        default:
                            return Task.FromResult(ToolResult.Error("Unknown schedule action."));
                    }

                    return Task.FromResult(result is null
                        ? ToolResult.Error("That change is not possible for this schedule right now.")
                        : ToolResult.Ok(new { status = verb == "edit" ? "edited" : verb + "d", task = Shape(result) }));
                },
                args => $"{args.GetString("action")} schedule {args.GetInt("ref")?.ToString(CultureInfo.InvariantCulture) ?? Clip(args.GetString("query") ?? string.Empty)}",
                null,
                args =>
                {
                    var verb = args.GetString("action");
                    if (verb is "delete")
                    {
                        return ToolSafety.ReversibleAction;
                    }

                    // Running a COMMAND schedule right now is an action like any other: it asks.
                    if (verb is "run_now" && Resolve(args) is { Action: ScheduleAction.Command })
                    {
                        return ToolSafety.ReversibleAction;
                    }

                    return ToolSafety.LowRiskAction;
                }) { HiddenFromModel = true },

            new ToolDefinition(
                Timezone,
                "Read or change the time zone schedules use.",
                [new ToolParameter("zone", "A time zone id to set (omit to read).", ToolParameterKind.String, false, 64)],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    if (args.GetString("zone") is { Length: > 0 } zone)
                    {
                        return Task.FromResult(scheduler.SetTimeZone(zone)
                            ? ToolResult.Ok(new { status = "set", zone = scheduler.TimeZoneId })
                            : ToolResult.Error("I do not know that time zone."));
                    }

                    return Task.FromResult(ToolResult.Ok(new { status = "zone", zone = scheduler.TimeZoneId }));
                },
                args => args.GetString("zone") is { Length: > 0 } z ? $"Set the scheduling time zone to {Clip(z)}" : "Read the scheduling time zone",
                null,
                args => args.GetString("zone") is { Length: > 0 } ? ToolSafety.ReversibleAction : ToolSafety.ReadOnlySafe) { HiddenFromModel = true },
        ];
    }

    private static string Clip(string text) => text.Length <= 60 ? text : text[..60] + "…";

    /// <summary>A scheduled command must be one the deterministic router understands, and never itself a scheduling or memory-erasing request.</summary>
    private static bool CanRunLocally(string body)
    {
        if (new LocalIntentRouter().TryRoute(body) is not { } intent)
        {
            return false;
        }

        // A consequential command (for example erasing memories) may be scheduled: every occurrence asks for approval again.
        return !intent.Tool.StartsWith("schedule_", StringComparison.Ordinal) && intent.Tool is not MemoryTools.Import;
    }
}

/// <summary>Groups a freshly created reminder under the owner's current focus project, if there is one. It never changes the schedule.</summary>
public interface IScheduleLinker
{
    /// <summary>The name of the project the schedule was linked to, or null when there was no current focus.</summary>
    string? LinkToFocus(int scheduleRef);
}

/// <summary>The bounded, tagged working-context block for a model request (null when nothing is relevant).</summary>
public interface IAgentContextSource
{
    string? ContextFor(string request);
}
