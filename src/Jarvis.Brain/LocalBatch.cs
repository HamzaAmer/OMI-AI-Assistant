using System.Text.RegularExpressions;

namespace Jarvis.Brain;

/// <summary>
/// Formatting-only cleanup of an owner's line before it is matched: list markers and sentence punctuation at the edges. It never
/// touches the inside of a line, so names, paths, numbers and quoted text are preserved; it does not guess intent.
/// </summary>
public static class LocalInputText
{
    private static readonly Regex LeadingMarker = new(
        @"^(?:[-–—−‐‑]+\s+|[•·▪●*]+\s*|\(?[0-9٠-٩۰-۹]{1,2}[.)]\s+|[0-9٠-٩۰-۹]{1,2}\s*[-–—]\s+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex TrailingPunctuation = new(@"[\s.؟?!،,؛;]+$", RegexOptions.CultureInvariant);

    /// <summary>Removes list markers (bullets, dashes followed by a space, "1." / "1)") from the start of the line.</summary>
    public static string StripLeading(string line)
    {
        var text = RemoveFormatting(line).Trim();
        for (var i = 0; i < 3; i++)
        {
            var next = LeadingMarker.Replace(text, string.Empty, 1).TrimStart();
            if (next.Length == text.Length)
            {
                break;
            }

            text = next;
        }

        return text;
    }

    /// <summary>Removes invisible direction and joiner marks that phone keyboards insert; they are never content.</summary>
    public static string RemoveFormatting(string text)
    {
        if (!text.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
        {
            return text;
        }

        return string.Concat(text.Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format));
    }

    /// <summary>Removes list markers at the start and sentence punctuation at the end.</summary>
    public static string Strip(string line) => TrailingPunctuation.Replace(StripLeading(line), string.Empty).Trim();
}

/// <summary>One step of an ordered batch: the owner's text for it and, when it is a recognized local command, its intent.</summary>
public sealed record LocalPlanStep(string Text, LocalIntent? Intent);

/// <summary>
/// Splits one owner message into an ordered list of steps, conservatively. It only splits on strong boundaries (a new line, a
/// semicolon) or, inside one line, on question marks and spaced dashes when every piece independently is a complete local command.
/// A line that is not a local command stays one step for the model, whole. It never builds a sentence parser and never reorders.
/// </summary>
public sealed class LocalCommandPlanner(ILocalIntentRouter router)
{
    public const int MaxSteps = 8;
    public const int MaxLength = 800;

    private static readonly Regex QuestionBoundary = new(@"(?<=[؟?])\s+", RegexOptions.CultureInvariant);
    private static readonly Regex SpacedDash = new(@"\s+[-–—−]\s+", RegexOptions.CultureInvariant);
    private static readonly Regex Conjunction = new(@"^(?:(?:and|then|also|ثم|بعدين|وبعدين)\s+|و(?=\S))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The ordered steps when the message is a batch containing at least one local command; otherwise null.</summary>
    public IReadOnlyList<LocalPlanStep>? Plan(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLength || text.Contains("Attached file (chosen by the owner)", StringComparison.Ordinal))
        {
            return null;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split(['\n', ';', '؛'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var steps = new List<LocalPlanStep>();
        foreach (var raw in lines)
        {
            var line = LocalInputText.StripLeading(raw);
            if (line.Length == 0)
            {
                continue;
            }

            steps.AddRange(SplitLine(line));
            if (steps.Count > MaxSteps)
            {
                return null;
            }
        }

        return steps.Count >= 2 && steps.Any(s => s.Intent is not null) ? steps : null;
    }

    private List<LocalPlanStep> SplitLine(string line)
    {
        if (Match(line) is { } whole)
        {
            return [whole];
        }

        var parts = QuestionBoundary.Split(line).SelectMany(p => SpacedDash.Split(p)).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (parts.Count > 1)
        {
            var matched = parts.Select(Match).ToList();
            if (matched.All(m => m is not null))
            {
                return [.. matched.Select(m => m!)];
            }
        }

        return [new LocalPlanStep(line, null)];
    }

    private LocalPlanStep? Match(string segment)
    {
        // A joining word ("و", "and", "then") is dropped first: "والواي فاي شغال" must not be read as an application called "والواي فاي".
        // If what remains is not a command, the segment is tried as written ("وطي الصوت" really starts with a verb).
        LocalIntent? intent = null;
        if (Conjunction.Match(segment) is { Success: true, Length: > 0 } conjunction)
        {
            intent = router.TryRoute(segment[conjunction.Length..]);
        }

        intent ??= router.TryRoute(segment);
        return intent is null ? null : new LocalPlanStep(segment, intent);
    }
}
