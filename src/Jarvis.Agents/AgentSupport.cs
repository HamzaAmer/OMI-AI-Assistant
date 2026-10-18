using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.Agents;

public sealed record PlannedStep(string Description, string? Family);

public sealed record AgentPlan(string Objective, string CompletionCriteria, IReadOnlyList<string> Assumptions, IReadOnlyList<PlannedStep> Steps);

/// <summary>The result of reading a planner answer: a valid plan, a question for the owner, or the reason the answer was refused.</summary>
public sealed record PlanParseResult(AgentPlan? Plan, string? Question, string? Error)
{
    public static PlanParseResult Ok(AgentPlan plan) => new(plan, null, null);

    public static PlanParseResult Ask(string question) => new(null, question, null);

    public static PlanParseResult Refused(string error) => new(null, null, error);
}

/// <summary>
/// Reads the planner's answer into a structured plan and refuses anything else. The model's text is never executed: only a family id
/// the catalog knows and a short description survive, and a step that tries to carry a command, script or tool of its own is rejected.
/// </summary>
public static partial class AgentPlanParser
{
    public const string NoFamily = "none";

    private static readonly HashSet<string> AllowedStepProperties = new(StringComparer.Ordinal) { "description", "family", "tool" };

    [GeneratedRegex(@"powershell|pwsh|cmd\.exe|cmd /c|\bbash\b|invoke-expression|\biex\b|wscript|cscript|rundll32|regsvr32|certutil|mshta|rm -rf|format c:|<script", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShellLike();

    public static PlanParseResult Parse(string? answer, IAgentCatalog catalog, int maxSteps)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return PlanParseResult.Refused("empty answer");
        }

        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return PlanParseResult.Refused("not a JSON object");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer[start..(end + 1)]);
        }
        catch (JsonException)
        {
            return PlanParseResult.Refused("malformed JSON");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return PlanParseResult.Refused("not a JSON object");
            }

            if (root.TryGetProperty("ask", out var ask) && ask.ValueKind == JsonValueKind.String && ask.GetString()!.Trim() is { Length: > 0 } question)
            {
                return PlanParseResult.Ask(question.Length > 300 ? question[..300] : question);
            }

            if (!root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
            {
                return PlanParseResult.Refused("no steps");
            }

            if (steps.GetArrayLength() == 0)
            {
                return PlanParseResult.Refused("empty plan");
            }

            if (steps.GetArrayLength() > maxSteps)
            {
                return PlanParseResult.Refused($"too many steps (max {maxSteps})");
            }

            var planned = new List<PlannedStep>();
            foreach (var step in steps.EnumerateArray())
            {
                if (step.ValueKind != JsonValueKind.Object)
                {
                    return PlanParseResult.Refused("malformed step");
                }

                if (step.EnumerateObject().Any(p => !AllowedStepProperties.Contains(p.Name)))
                {
                    return PlanParseResult.Refused("unsupported step property");
                }

                var description = step.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()!.Trim() : string.Empty;
                if (description.Length is 0 or > 200)
                {
                    return PlanParseResult.Refused("step description missing or too long");
                }

                if (ShellLike().IsMatch(description))
                {
                    return PlanParseResult.Refused("unsupported action");
                }

                string? family = null;
                if (step.TryGetProperty("family", out var f) && f.ValueKind == JsonValueKind.String && f.GetString()!.Trim() is { Length: > 0 } named
                    && !named.Equals(NoFamily, StringComparison.OrdinalIgnoreCase))
                {
                    var known = catalog.Families.FirstOrDefault(x => x.Id.Equals(named, StringComparison.OrdinalIgnoreCase));
                    if (known is null)
                    {
                        return PlanParseResult.Refused("unknown family");
                    }

                    family = known.Id;
                }

                if (step.TryGetProperty("tool", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } tool
                    && (family is null || !catalog.ToolsOf(family).Any(x => x.Name == tool)))
                {
                    return PlanParseResult.Refused("unknown tool");
                }

                planned.Add(new PlannedStep(description, family));
            }

            // Reasoning-only steps that follow each other are one step: each extra one would be another model turn that only re-reads the
            // same observations (and a chance to lose detail), never new evidence.
            var merged = new List<PlannedStep>();
            foreach (var step in planned)
            {
                if (step.Family is null && merged.Count > 0 && merged[^1].Family is null)
                {
                    var joined = merged[^1].Description + "; " + step.Description;
                    merged[^1] = merged[^1] with { Description = joined.Length > 200 ? joined[..200] : joined };
                }
                else
                {
                    merged.Add(step);
                }
            }

            planned = merged;
            var objective = Text(root, "objective", 200);
            var criteria = Text(root, "completion_criteria", 300);
            if (ShellLike().IsMatch(objective))
            {
                return PlanParseResult.Refused("unsupported action");
            }

            var assumptions = new List<string>();
            if (root.TryGetProperty("assumptions", out var a) && a.ValueKind == JsonValueKind.Array)
            {
                assumptions.AddRange(a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim())
                    .Where(x => x.Length > 0).Select(x => x.Length > 150 ? x[..150] : x).Take(5));
            }

            return PlanParseResult.Ok(new AgentPlan(objective, criteria, assumptions, planned));
        }
    }

    private static string Text(JsonElement root, string name, int max)
    {
        var value = root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim() : string.Empty;
        return value.Length > max ? value[..max] : value;
    }
}

/// <summary>Turns a tool's result into a small, safe observation for the model. Big results are summarized and say that they were; nothing is dumped.</summary>
public static class AgentObservations
{
    private const int MaxItems = 6;
    private const int MaxProperties = 14;
    private const int MaxText = 120;
    private const int MaxDepth = 3;

    public static string Compact(string content, int maxChars)
    {
        var text = ToCompactText(content);
        return text.Length <= maxChars ? text : text[..Math.Max(0, maxChars - 16)] + " …[truncated]";
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];

    /// <summary>The identity of a call for loop detection: the tool and its arguments with the properties in a fixed order.</summary>
    public static string Fingerprint(string tool, string argumentsJson)
    {
        string canonical;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            var builder = new StringBuilder();
            Canonical(document.RootElement, builder);
            canonical = builder.ToString();
        }
        catch (JsonException)
        {
            canonical = argumentsJson.Trim();
        }

        return tool + "|" + Hash(canonical);
    }

    private static void Canonical(JsonElement element, StringBuilder builder)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    builder.Append(property.Name).Append(':');
                    Canonical(property.Value, builder);
                    builder.Append(',');
                }

                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                foreach (var item in element.EnumerateArray())
                {
                    Canonical(item, builder);
                    builder.Append(',');
                }

                builder.Append(']');
                break;
            default:
                builder.Append(element.GetRawText());
                break;
        }
    }

    private static string ToCompactText(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var builder = new StringBuilder();
            Write(document.RootElement, builder, 0);
            return builder.ToString();
        }
        catch (JsonException)
        {
            var flat = content.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.Length > 600 ? flat[..600] + " …" : flat;
        }
    }

    private static void Write(JsonElement element, StringBuilder builder, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (depth >= MaxDepth)
                {
                    builder.Append("{…}");
                    return;
                }

                builder.Append('{');
                var shown = 0;
                var total = 0;
                foreach (var property in element.EnumerateObject())
                {
                    total++;
                    if (shown >= MaxProperties)
                    {
                        continue;
                    }

                    if (shown++ > 0)
                    {
                        builder.Append(", ");
                    }

                    builder.Append(property.Name).Append(": ");
                    Write(property.Value, builder, depth + 1);
                }

                if (total > shown)
                {
                    builder.Append(", …+").Append(total - shown).Append(" more");
                }

                builder.Append('}');
                break;
            case JsonValueKind.Array:
                var count = element.GetArrayLength();
                if (depth >= MaxDepth)
                {
                    builder.Append('[').Append(count).Append(" items]");
                    return;
                }

                builder.Append('[');
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (index >= MaxItems)
                    {
                        break;
                    }

                    if (index++ > 0)
                    {
                        builder.Append(", ");
                    }

                    Write(item, builder, depth + 1);
                }

                if (count > MaxItems)
                {
                    builder.Append(", …+").Append(count - MaxItems).Append(" more (ask for the next page if needed)");
                }

                builder.Append(']');
                break;
            case JsonValueKind.String:
                var value = element.GetString() ?? string.Empty;
                builder.Append('"').Append(value.Length > MaxText ? value[..MaxText] + "…" : value).Append('"');
                break;
            default:
                builder.Append(element.GetRawText());
                break;
        }
    }
}
