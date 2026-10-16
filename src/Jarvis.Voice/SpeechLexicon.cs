using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.Voice;

/// <summary>One whole-word (or whole-phrase) substitution: what a speech recognizer tends to write, and what it should have written.</summary>
public sealed record LexiconRule(string Heard, string Write);

/// <summary>
/// The owner's personal speech lexicon: deterministic, bounded text substitutions applied to a transcript before it reaches the Brain,
/// to correct how the recognizer writes recurring names (JARVIS, an application, a project). It is deliberately not a model and not an
/// intent matcher: a rule replaces a whole word or phrase with exact text and nothing else, never changes the meaning of a sentence,
/// and cannot execute anything. Rules come from two places: a short built-in default list and the owner's own JSON file in the runtime
/// data directory (never committed). Every application is counted so it can be audited.
/// </summary>
public sealed class SpeechLexicon
{
    public const int MaxRules = 200;
    public const int MaxLength = 40;
    private const int MaxFileBytes = 32 * 1024;

    // Built-in, safe defaults: how Arabic recognizers commonly write the assistant's own name inside a sentence.
    private static readonly LexiconRule[] Defaults =
    [
        new("جارفس", "JARVIS"),
        new("جارفيس", "JARVIS"),
        new("جاريس", "JARVIS"),
        new("جارفز", "JARVIS"),
    ];

    private readonly object _gate = new();
    private IReadOnlyList<(Regex Pattern, string Write, string Heard)> _rules = [];
    private int _applications;

    public SpeechLexicon(string? path = null)
    {
        Reload(path);
    }

    /// <summary>The rules currently in force (defaults first, then the owner's).</summary>
    public IReadOnlyList<LexiconRule> Rules
    {
        get
        {
            lock (_gate)
            {
                return [.. _rules.Select(r => new LexiconRule(r.Heard, r.Write))];
            }
        }
    }

    /// <summary>How many substitutions have been applied since start (a counter for audit; never text).</summary>
    public int Applications => Volatile.Read(ref _applications);

    /// <summary>Loads the owner's rules from <paramref name="path"/> (a JSON array of {heard, write}). A damaged or oversized file is ignored.</summary>
    public void Reload(string? path)
    {
        var loaded = new List<LexiconRule>(Defaults);
        try
        {
            if (path is not null && File.Exists(path) && new FileInfo(path).Length <= MaxFileBytes)
            {
                var owner = JsonSerializer.Deserialize<List<RuleFile>>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
                foreach (var entry in owner)
                {
                    if (Valid(entry.Heard) && Valid(entry.Write) && loaded.Count < MaxRules)
                    {
                        loaded.Add(new LexiconRule(entry.Heard!.Trim(), entry.Write!.Trim()));
                    }
                }
            }
        }
        catch (Exception failure) when (failure is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable lexicon leaves the defaults in force; it never stops voice.
        }

        var compiled = loaded
            .Select(r => (Pattern: new Regex(@"(?<![\p{L}\p{N}])" + Regex.Escape(r.Heard) + @"(?![\p{L}\p{N}])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase), r.Write, r.Heard))
            .ToList();
        lock (_gate)
        {
            _rules = compiled;
        }
    }

    /// <summary>The transcript with each rule applied once, in order. Returns the same text when nothing matched.</summary>
    public string Apply(string transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript))
        {
            return transcript;
        }

        IReadOnlyList<(Regex Pattern, string Write, string Heard)> rules;
        lock (_gate)
        {
            rules = _rules;
        }

        var text = transcript;
        foreach (var (pattern, write, _) in rules)
        {
            var next = pattern.Replace(text, write.Replace("$", "$$"));
            if (!ReferenceEquals(next, text) && next != text)
            {
                Interlocked.Increment(ref _applications);
                text = next;
            }
        }

        return text;
    }

    private static bool Valid(string? value) =>
        value is { Length: > 0 and <= MaxLength } && value.All(c => !char.IsControl(c)) && value.Trim().Length > 0;

    private sealed record RuleFile(string? Heard, string? Write);
}
