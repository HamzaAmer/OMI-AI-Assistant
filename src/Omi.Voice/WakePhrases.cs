using System.Text.RegularExpressions;

namespace Omi.Voice;

/// <summary>
/// The phrases that wake OMI from standby: the configured wake phrase (the name) plus the owner's aliases. It is a list, not
/// three strings in a recognizer: an Arabic phrase or an owner's own phrase is one more entry in <see cref="VoiceSettings.WakeAliases"/>
/// and needs no change anywhere else. Matching is whole-phrase and after the same normalization every other spoken line gets, so
/// casing and punctuation never matter. It only decides whether a short utterance WAS a wake phrase; it never turns speech into a command.
/// </summary>
public static class WakePhrases
{
    public const int MaxPhrases = 12;
    public const int MaxLength = 40;

    /// <summary>The aliases a fresh install wakes to, in addition to the wake phrase itself ("Omi").</summary>
    public static IReadOnlyList<string> DefaultAliases { get; } = ["Hey Omi", "Wake up", "Wake up friend"];

    private static readonly HashSet<string> Greetings = new(StringComparer.Ordinal) { "hey", "hi", "ok", "okay", "hello" };

    /// <summary>The wake phrase first, then each valid alias once (bounded in count and length).</summary>
    public static IReadOnlyList<string> All(string primary, IEnumerable<string>? aliases)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var phrase in new[] { primary }.Concat(aliases ?? []))
        {
            var trimmed = (phrase ?? string.Empty).Trim();
            if (trimmed.Length is 0 or > MaxLength || trimmed.Any(char.IsControl) || list.Count >= MaxPhrases)
            {
                continue;
            }

            if (seen.Add(VoiceGrammar.Normalize(trimmed)))
            {
                list.Add(trimmed);
            }
        }

        return list;
    }

    /// <summary>True when what a recognizer heard IS one of the wake phrases (the name alone may be a near-miss of the name).</summary>
    public static bool IsWake(string heard, IReadOnlyList<string> phrases)
    {
        var text = VoiceGrammar.Normalize(heard);
        if (text.Length == 0 || phrases.Count == 0)
        {
            return false;
        }

        foreach (var phrase in phrases)
        {
            if (text == VoiceGrammar.Normalize(phrase))
            {
                return true;
            }
        }

        // "Omi" (or a near-miss of it), with or without a greeting before it: the name is always a wake phrase on its own.
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var name = words.Length > 1 && Greetings.Contains(words[0]) ? string.Join(' ', words[1..]) : text;
        return WakeNameMatcher.IsNear(name, phrases[0]);
    }

    /// <summary>
    /// What is left of a transcript once a leading wake phrase is taken off it. A phrase that carries the name ("Hey Omi, open
    /// Calculator") always comes off. A phrase that does not ("Wake up at seven") comes off only when it is the whole utterance, so
    /// a command that happens to begin with those words is never cut.
    /// </summary>
    public static string StripLeading(string transcript, IReadOnlyList<string> phrases)
    {
        var name = phrases.Count > 0 ? VoiceGrammar.Normalize(phrases[0]) : string.Empty;
        foreach (var phrase in phrases.OrderByDescending(p => p.Length))
        {
            var words = VoiceGrammar.Normalize(phrase).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }

            var pattern = "^\\W*" + string.Join(@"[\W_]+", words.Select(Regex.Escape)) + @"(?![\p{L}\p{N}])[\s,،:.!?\-]*";
            var match = Regex.Match(transcript, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success)
            {
                continue;
            }

            var rest = transcript[match.Length..];
            var carriesName = name.Length > 0 && words.Contains(name);
            if (carriesName || rest.Trim().Length == 0)
            {
                return rest.Trim();
            }
        }

        return transcript;
    }
}
