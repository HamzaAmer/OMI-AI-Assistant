using System.Globalization;
using System.Text.Json;
using Jarvis.Intelligence;

namespace Jarvis.Brain;

/// <summary>
/// The personal agent's tool surface (hidden from the model; reached by the deterministic local router). Reads are read-only; writes
/// are low-risk changes to the owner's own structured context. Nothing here can reach a capability: it calls the intelligence layer,
/// which only reads and writes agent records.
/// </summary>
public static class AgentTools
{
    public const string Do = "agent_do";

    private static readonly HashSet<string> Reads = new(StringComparer.Ordinal)
    {
        "focus", "projects", "project_status", "project_next", "next", "goals", "loops", "brief", "routines",
    };

    public static IReadOnlyList<ToolDefinition> CreateAll(PersonalAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return
        [
            new ToolDefinition(
                Do,
                "Read or update the owner's projects, goals, follow-ups, milestones and current focus. Local routing only.",
                [
                    new ToolParameter("action", "The agent action.", ToolParameterKind.String, true, 24),
                    new ToolParameter("name", "A project name or number.", ToolParameterKind.String, false, 80),
                    new ToolParameter("text", "A title or note.", ToolParameterKind.String, false, 240),
                    new ToolParameter("ref", "An item number.", ToolParameterKind.Integer, false, 0, 1, 1_000_000),
                    new ToolParameter("priority", "1 (highest) to 5.", ToolParameterKind.Integer, false, 0, 1, 5),
                    new ToolParameter("date", "A date, yyyy-MM-dd.", ToolParameterKind.String, false, 10),
                    new ToolParameter("project", "A project name to link to.", ToolParameterKind.String, false, 80),
                    new ToolParameter("other", "A second number (a reminder number, or a cadence in days).", ToolParameterKind.Integer, false, 0, 1, 1_000_000),
                ],
                ToolSafety.LowRiskAction,
                (args, _) =>
                {
                    DateTimeOffset? date = null;
                    if (args.GetString("date") is { Length: > 0 } text
                        && DateTimeOffset.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                    {
                        date = parsed;
                    }

                    var reply = agent.Execute(new AgentCommand(
                        args.GetString("action") ?? string.Empty, args.GetString("name"), args.GetString("text"), args.GetInt("ref"),
                        args.GetInt("priority"), date, args.GetString("project"), args.GetInt("other")));
                    var json = JsonSerializer.Serialize(new { ok = reply.Ok, ar = reply.Arabic, en = reply.English });
                    return Task.FromResult(new ToolResult(reply.Ok, json));
                },
                args => $"Update personal context ({args.GetString("action")})",
                null,
                args => Reads.Contains(args.GetString("action") ?? string.Empty) ? ToolSafety.ReadOnlySafe : ToolSafety.LowRiskAction) { HiddenFromModel = true },
        ];
    }
}