using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.Agents;

/// <summary>Whether an observation holds everything the tool found. An agent may only make an exhaustive claim from a COMPLETE one.</summary>
public enum ObservationCompleteness
{
    /// <summary>Not known (a result that is not a list and was not described by its tool).</summary>
    Unknown,

    /// <summary>All of it is here.</summary>
    Complete,

    /// <summary>Some of it is not here: the tool paged or truncated, or the observation had to leave entries out.</summary>
    Partial,
}

/// <summary>A tool result in the form an agent may reason over: bounded text with an explicit statement of what is and is not in it.</summary>
public sealed record AgentObservation(
    string Text,
    ObservationCompleteness Completeness,
    int Shown,
    int? Total,
    int Omitted,
    string? OrderedBy,
    bool ToolHasMore);

/// <summary>
/// Turns what a capability returned into an observation WITHOUT losing what matters: a list keeps its ranking, its leading entries and
/// the counts, and says how many entries are not shown and why. The model that reads it can therefore never mistake a bounded
/// subset for the whole.
/// </summary>
public static class AgentEvidence
{
    private static readonly string[] TotalKeys = ["total", "matched", "count"];
    private static readonly string[] MoreKeys = ["more", "hasMore", "has_more", "truncated", "partial"];
    private static readonly HashSet<string> MetadataKeys = new(StringComparer.OrdinalIgnoreCase)
        { "total", "matched", "count", "shown", "more", "hasMore", "has_more", "truncated", "partial", "note", "entries", "results" };
    private static readonly string[] NameKeys = ["name", "title", "displayName", "app", "application", "process", "url", "path"];
    private static readonly string[] FactKeys = ["size", "kind", "type", "status", "modified", "cpu", "memory", "ram", "pid", "state"];

    public static AgentObservation Observe(string content, int maxChars, int maxItems, string? orderedBy = null, bool cutBeforeThisPoint = false)
    {
        content ??= string.Empty;
        var cut = cutBeforeThisPoint || content.EndsWith("...[truncated]", StringComparison.Ordinal);
        JsonDocument? document = null;
        if (!cut)
        {
            try
            {
                document = JsonDocument.Parse(content);
            }
            catch (JsonException)
            {
            }
        }

        if (document is null)
        {
            return Plain(content, maxChars, cut);
        }

        using (document)
        {
            var root = document.RootElement;
            var found = FindList(root);
            return found is { } list ? FromList(root, list, maxChars, maxItems, orderedBy) : FromValue(root, maxChars);
        }
    }

    /// <summary>The weakest completeness of several observations: one partial input makes any conclusion partial.</summary>
    public static ObservationCompleteness Weakest(IEnumerable<ObservationCompleteness> inputs)
    {
        var all = inputs.ToList();
        return all.Contains(ObservationCompleteness.Partial) ? ObservationCompleteness.Partial
            : all.Contains(ObservationCompleteness.Unknown) ? ObservationCompleteness.Unknown
            : ObservationCompleteness.Complete;
    }

    /// <summary>
    /// The part of an observation a later model turn gets: whole lines up to the budget, with the completeness header always first. If lines
    /// had to go, the text says so, so the header's "showing N" is never read as more than what follows it.
    /// </summary>
    public static string Digest(string? observation, int maxChars)
    {
        var text = observation ?? string.Empty;
        if (text.Length <= maxChars)
        {
            return text;
        }

        var cut = text.LastIndexOf('\n', Math.Min(maxChars, text.Length - 1));
        var kept = cut > 0 ? text[..cut] : text[..maxChars];
        return kept + "\n[digest: further lines left out]";
    }

    /// <summary>An observation as the owner may read it: the same facts without the instruction that is only meant for the model.</summary>
    public static string ForOwner(string? observation) =>
        (observation ?? string.Empty).Replace(". Do not claim these are all the results.]", "]", StringComparison.Ordinal);

    /// <summary>The ordering a call asked for, as "size_desc", from its arguments (null when it asked for none).</summary>
    public static string? OrderedBy(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            var sort = root.TryGetProperty("sort", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var order = root.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            return string.IsNullOrWhiteSpace(sort) ? null : string.IsNullOrWhiteSpace(order) ? sort : sort + "_" + order;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- claims

    private static readonly Regex[] Overclaims =
    [
        new(@"\bno (other|further|more|additional|remaining)\b[^.\n]{0,40}\b(files?|results?|entries|items?|matches|processes|apps?|applications?|pages?|folders?|installers?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\b(these|those|this) (are|is) (all|every|the only|the complete)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\bnothing (else|more|further)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\b(all|every) (of )?the (files|results|entries|items)\b[^.\n]{0,30}\b(are|were|is)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\bno (large|big|significant) (files?|ones)\b[^.\n]{0,25}\b(other|else|besides)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"لا (يوجد|توجد|فيه) (ملفات |نتائج |عناصر )?(اخرى|أخرى|غيرها|غير ذلك|اخري)", RegexOptions.CultureInvariant),
        new(@"(هذه|هذي|هاذي|هذا) (هي )?(كل|جميع|الوحيد)", RegexOptions.CultureInvariant),
        new(@"لا شيء (اخر|آخر|أخر)|ما فيه غيرها|ما في غيرها", RegexOptions.CultureInvariant),
    ];

    /// <summary>True when a text claims that nothing else exists or that what it lists is everything. Only legitimate when the evidence is COMPLETE.</summary>
    public static bool ClaimsToBeExhaustive(string? text) => !string.IsNullOrWhiteSpace(text) && Overclaims.Any(r => r.IsMatch(text));

    /// <summary>The text without the sentences that claim nothing else exists. What the text still says about what was seen stays.</summary>
    public static string WithoutExhaustiveClaims(string text)
    {
        var kept = Regex.Split(text, @"(?<=[.!?؟\n])\s+").Where(sentence => sentence.Length > 0 && !ClaimsToBeExhaustive(sentence)).ToList();
        return kept.Count == 0 ? "[Analysis limited to the entries shown; no claim is made about the rest.]" : string.Join(" ", kept);
    }

    /// <summary>
    /// A summary assembled from the recorded facts only, never from a model: what was observed (with its completeness), and whether anything
    /// was changed. Used when a model summary overclaims, or when no model can write one.
    /// </summary>
    public static string SafeSummary(AgentRun run)
    {
        var arabic = run.Goal.Any(c => c is >= '؀' and <= 'ۿ');
        var steps = run.Steps.Where(s => s.Status == StepStatus.Succeeded && s.Family is not null && !string.IsNullOrWhiteSpace(s.Observation)).ToList();
        var builder = new StringBuilder();
        builder.Append(arabic ? "ملخص مبني على ما تم رصده فقط:" : "Summary based only on what was observed:");
        foreach (var step in steps.Take(3))
        {
            builder.Append('\n').Append(ForOwner(Digest(step.Observation, 1100)));
        }

        if (steps.Count == 0)
        {
            builder.Append(arabic ? "\nلم يتم رصد نتائج." : "\nNo results were observed.");
        }

        var changed = run.Steps.Any(s => s.Invoked);
        builder.Append('\n').Append(changed
            ? (arabic ? "تنبيه: بعض الخطوات قد تكون غيّرت شيئاً." : "Note: some steps may have changed something.")
            : (arabic ? "لم يتم تغيير أو حذف أو نقل أي شيء." : "Nothing was changed, deleted or moved."));
        return builder.ToString();
    }

    /// <summary>One line that discloses what the summary rests on, for a partial result (in the owner's language). Empty when nothing was partial.</summary>
    public static string Disclosure(AgentRun run)
    {
        var arabic = run.Goal.Any(c => c is >= '؀' and <= 'ۿ');
        var partial = run.Steps.Where(s => s.Status == StepStatus.Succeeded && s.Family is not null && s.ObservationCompleteness == ObservationCompleteness.Partial && s.ObservationShown is not null).ToList();
        if (partial.Count == 0)
        {
            return string.Empty;
        }

        var parts = partial.Select(s => s.ObservationTotal is { } total
            ? (arabic ? $"{s.ObservationShown} من {total}" : $"{s.ObservationShown} of {total}")
            : (arabic ? $"{s.ObservationShown} على الأقل" : $"the {s.ObservationShown} returned"));
        return arabic ? $"(مبني على {string.Join("، ", parts)} عنصراً ظاهراً، وليس كل النتائج.)" : $"(Based on {string.Join(", ", parts)} entries shown, not necessarily all of them.)";
    }

    // ---- building observations

    private static JsonElement? FindList(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonElement? best = null;
        var bestLength = -1;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > bestLength)
            {
                best = property.Value;
                bestLength = property.Value.GetArrayLength();
            }
        }

        return best;
    }

    private static AgentObservation FromList(JsonElement root, JsonElement list, int maxChars, int maxItems, string? orderedBy)
    {
        var items = list.EnumerateArray().ToList();
        var n = items.Count;
        int? total = null;
        var more = false;
        string? note = null;
        var scalars = new StringBuilder();
        string? commonLocation = null;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in TotalKeys)
            {
                if (root.TryGetProperty(key, out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var value))
                {
                    total = value;
                    break;
                }
            }

            foreach (var key in MoreKeys)
            {
                if (root.TryGetProperty(key, out var m) && m.ValueKind == JsonValueKind.True)
                {
                    more = true;
                }
            }

            note = root.TryGetProperty("note", out var nt) && nt.ValueKind == JsonValueKind.String ? nt.GetString() : null;
            var shownProps = 0;
            foreach (var property in root.EnumerateObject())
            {
                if (MetadataKeys.Contains(property.Name) || property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Object || shownProps >= 8)
                {
                    continue;
                }

                var text = Clip(property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? string.Empty : property.Value.GetRawText(), 80);
                scalars.Append(shownProps++ == 0 ? string.Empty : ", ").Append(property.Name).Append('=').Append(text);
                if (property.Name is "folder" or "within" or "path" && property.Value.ValueKind == JsonValueKind.String)
                {
                    commonLocation = property.Value.GetString();
                }
            }
        }

        var toolPartial = more || (total is { } declared && declared > n);
        const int HeaderRoom = 300;
        var budget = Math.Max(200, maxChars - HeaderRoom - scalars.Length - 8);
        var lines = new List<string>();
        var used = 0;
        for (var i = 0; i < n && i < maxItems; i++)
        {
            var line = $"{i + 1}. {ItemText(items[i], commonLocation)}";
            if (used + line.Length + 1 > budget && lines.Count > 0)
            {
                break;
            }

            lines.Add(line);
            used += line.Length + 1;
        }

        var shown = lines.Count;
        var omittedHere = n - shown;
        var partial = toolPartial || omittedHere > 0;
        int? knownTotal = total is { } tv && tv >= n ? tv : null;
        var order = string.IsNullOrWhiteSpace(orderedBy) ? string.Empty : $", ordered by {orderedBy}";
        var totalText = knownTotal?.ToString() ?? (toolPartial ? $"at least {n}" : n.ToString());
        var notShown = knownTotal is { } k ? k - shown : omittedHere;
        var heading = partial
            ? $"[PARTIAL: showing {shown} of {totalText} entries{order}; {notShown} not shown"
                + (more ? "; the tool reports more results exist (a larger limit or a narrower query would show them)" : string.Empty)
                + (string.IsNullOrWhiteSpace(note) ? string.Empty : "; tool note: " + Clip(note, 120))
                + ". Do not claim these are all the results.]"
            : $"[COMPLETE: all {n} {(n == 1 ? "entry" : "entries")} shown{order}]";
        var text2 = new StringBuilder(heading);
        if (scalars.Length > 0)
        {
            text2.Append('\n').Append(scalars);
        }

        foreach (var line in lines)
        {
            text2.Append('\n').Append(line);
        }

        int? reportedTotal = knownTotal ?? (partial ? null : n);
        return new AgentObservation(
            text2.ToString(), partial ? ObservationCompleteness.Partial : ObservationCompleteness.Complete, shown, reportedTotal,
            knownTotal is { } kt ? Math.Max(0, kt - shown) : omittedHere, string.IsNullOrWhiteSpace(orderedBy) ? null : orderedBy, more);
    }

    private static AgentObservation FromValue(JsonElement root, int maxChars)
    {
        var builder = new StringBuilder();
        Write(root, builder, 0);
        var text = builder.ToString();
        if (text.Length <= maxChars)
        {
            return new AgentObservation(text, ObservationCompleteness.Complete, 1, 1, 0, null, false);
        }

        return new AgentObservation("[PARTIAL: the result was cut to fit]\n" + text[..Math.Max(0, maxChars - 40)] + " …", ObservationCompleteness.Partial, 1, null, 0, null, false);
    }

    private static AgentObservation Plain(string content, int maxChars, bool cut)
    {
        var flat = content.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (cut)
        {
            var keep = flat.EndsWith("...[truncated]", StringComparison.Ordinal) ? flat[..^14] : flat;
            return new AgentObservation("[PARTIAL: the tool result was cut before it reached the agent]\n" + Clip(keep, Math.Max(200, maxChars - 80)), ObservationCompleteness.Partial, 0, null, 0, null, false);
        }

        return flat.Length <= maxChars
            ? new AgentObservation(flat, ObservationCompleteness.Complete, 1, 1, 0, null, false)
            : new AgentObservation("[PARTIAL: the text was cut to fit]\n" + flat[..Math.Max(0, maxChars - 40)] + " …", ObservationCompleteness.Partial, 1, null, 0, null, false);
    }

    private static string ItemText(JsonElement item, string? commonLocation)
    {
        switch (item.ValueKind)
        {
            case JsonValueKind.String:
                return Clip(item.GetString() ?? string.Empty, 140);
            case JsonValueKind.Object:
                var parts = new List<string>();
                foreach (var key in NameKeys)
                {
                    if (item.TryGetProperty(key, out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()))
                    {
                        parts.Add(Clip(name.GetString()!, 90));
                        break;
                    }
                }

                foreach (var key in FactKeys)
                {
                    if (parts.Count < 5 && item.TryGetProperty(key, out var fact) && fact.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    {
                        parts.Add(Clip(fact.ValueKind == JsonValueKind.String ? fact.GetString() ?? string.Empty : fact.GetRawText(), 40));
                    }
                }

                if (item.TryGetProperty("location", out var location) && location.ValueKind == JsonValueKind.String && location.GetString() != commonLocation)
                {
                    parts.Add(Clip(location.GetString() ?? string.Empty, 60));
                }

                if (parts.Count == 0)
                {
                    var any = new StringBuilder();
                    Write(item, any, 2);
                    return Clip(any.ToString(), 140);
                }

                return string.Join(" | ", parts);
            default:
                return Clip(item.GetRawText(), 100);
        }
    }

    private static void Write(JsonElement element, StringBuilder builder, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (depth >= 3)
                {
                    builder.Append("{…}");
                    return;
                }

                builder.Append('{');
                var count = 0;
                foreach (var property in element.EnumerateObject())
                {
                    if (count++ >= 14)
                    {
                        builder.Append(", …");
                        break;
                    }

                    builder.Append(count > 1 ? ", " : string.Empty).Append(property.Name).Append(": ");
                    Write(property.Value, builder, depth + 1);
                }

                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[').Append(element.GetArrayLength()).Append(" items]");
                break;
            case JsonValueKind.String:
                builder.Append('"').Append(Clip(element.GetString() ?? string.Empty, 120)).Append('"');
                break;
            default:
                builder.Append(element.GetRawText());
                break;
        }
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
