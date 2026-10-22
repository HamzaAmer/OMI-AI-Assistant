using System.Text.Json;
using Omi.Intelligence;
using Omi.Scheduling;

namespace Omi.Brain;

/// <summary>
/// The owner's controls for the morning brief and the heads-up before appointments (hidden from the model; reached by the
/// deterministic local router). Reads are read-only; a change only alters what OMI tells the owner unasked, so it is low risk.
/// Nothing here runs a command, creates a schedule or asks for an approval.
/// </summary>
public static class ProactiveTools
{
    public const string Settings = "proactive_settings";

    private static readonly HashSet<string> Reads = new(StringComparer.Ordinal) { "status", "brief_now" };

    public static IReadOnlyList<ToolDefinition> CreateAll(Proactivity proactivity, PersonalAgent? agent = null, ICalendarFeed? calendar = null)
    {
        ArgumentNullException.ThrowIfNull(proactivity);

        ToolResult Reply(bool ok, string ar, string en) => new(ok, JsonSerializer.Serialize(new { ok, ar, en }));

        ToolResult Changed(ProactiveSettings _, string ar, string en) =>
            Reply(true, ar + "\n" + proactivity.Describe(arabic: true), en + "\n" + proactivity.Describe(arabic: false));

        return
        [
            new ToolDefinition(
                Settings,
                "Read or change the owner's morning brief and heads-up before appointments, or show today's brief. Local routing only.",
                [
                    new ToolParameter("action", "status, brief_now, brief_on, brief_off, brief_time, heads_up_on, heads_up_off or heads_up_minutes.", ToolParameterKind.String, true, 20),
                    new ToolParameter("minutes", "For brief_time: minutes after midnight. For heads_up_minutes: the lead time.", ToolParameterKind.Integer, false, 0, 0, 24 * 60 - 1),
                    new ToolParameter("lang", "ar or en: the language proactive notices use.", ToolParameterKind.String, false, 2),
                ],
                ToolSafety.LowRiskAction,
                async (args, cancellationToken) =>
                {
                    var action = args.GetString("action") ?? string.Empty;
                    var minutes = args.GetInt("minutes");
                    var arabic = args.GetString("lang") switch { "ar" => true, "en" => false, _ => (bool?)null };
                    ProactiveSettings Set(Func<ProactiveSettings, ProactiveSettings> change) =>
                        proactivity.Update(s => change(arabic is { } a ? s with { Arabic = a } : s));

                    switch (action)
                    {
                        case "status":
                            return Reply(true, proactivity.Describe(arabic: true), proactivity.Describe(arabic: false));
                        case "brief_now":
                            var now = proactivity.Scheduler.Clock.GetUtcNow();
                            var context = agent?.DailyContext();
                            var events = await TodayCalendarAsync(calendar, now, cancellationToken);
                            var ar = proactivity.ComposeBrief(now, arabic: true, context?.Arabic, events) ?? "ما عندك مواعيد اليوم ولا شي معلّق.";
                            var en = proactivity.ComposeBrief(now, arabic: false, context?.English, events) ?? "Nothing scheduled today and nothing pending.";
                            return Reply(true, ar, en);
                        case "brief_on":
                            return Changed(Set(s => s with { BriefOn = true }), "تمام، شغلت ملخص الصباح.", "Done, the morning brief is on.");
                        case "brief_off":
                            return Changed(Set(s => s with { BriefOn = false }), "تمام، وقفت ملخص الصباح.", "Done, the morning brief is off.");
                        case "brief_time" when minutes is { } minuteOfDay:
                            return Changed(Set(s => s with { BriefOn = true, BriefMinuteOfDay = minuteOfDay }), "تمام، غيرت وقت ملخص الصباح.", "Done, the morning brief time is changed.");
                        case "heads_up_on":
                            return Changed(Set(s => s with { HeadsUpOn = true }), "تمام، بنبهك قبل المواعيد.", "Done, I will give you a heads-up before appointments.");
                        case "heads_up_off":
                            return Changed(Set(s => s with { HeadsUpOn = false }), "تمام، وقفت التنبيه قبل المواعيد.", "Done, no more heads-ups before appointments.");
                        case "heads_up_minutes" when minutes is { } lead:
                            if (lead is < ProactiveSettings.MinHeadsUpMinutes or > ProactiveSettings.MaxHeadsUpMinutes)
                            {
                                return Reply(false,
                                    $"اختار وقت بين {ProactiveSettings.MinHeadsUpMinutes} و{ProactiveSettings.MaxHeadsUpMinutes} دقيقة.",
                                    $"Choose between {ProactiveSettings.MinHeadsUpMinutes} and {ProactiveSettings.MaxHeadsUpMinutes} minutes.");
                            }

                            return Changed(Set(s => s with { HeadsUpOn = true, HeadsUpMinutes = lead }), "تمام، غيرت وقت التنبيه قبل المواعيد.", "Done, the heads-up time is changed.");
                        default:
                            return Reply(false, "ما فهمتش شن تبي تغير في المبادرة.", "I did not understand that proactive setting.");
                    }
                },
                args => $"Proactive settings ({args.GetString("action")})",
                null,
                args => Reads.Contains(args.GetString("action") ?? string.Empty) ? ToolSafety.ReadOnlySafe : ToolSafety.LowRiskAction) { HiddenFromModel = true },
        ];
    }

    // The brief shown on request includes the calendar; a calendar that cannot be read leaves only the reminders.
    private static async Task<IReadOnlyList<CalendarEvent>> TodayCalendarAsync(ICalendarFeed? calendar, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (calendar is null)
        {
            return [];
        }

        try
        {
            return await calendar.EventsAsync(now, now + TimeSpan.FromHours(27), cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return [];
        }
    }
}
