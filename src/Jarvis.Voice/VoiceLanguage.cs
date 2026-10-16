using System.Text;
using System.Text.RegularExpressions;

namespace Jarvis.Voice;

/// <summary>What a spoken line that is addressed to the voice runtime itself (not to the Brain) means.</summary>
public enum VoiceCommand
{
    None,
    Sleep,
    StopSpeaking,
    MuteMicrophone,
}

/// <summary>
/// The few things the owner can say to the voice runtime itself. Every phrase is matched whole and after normalization, so a sentence
/// that merely contains one of these words is never a command. "mute" alone is deliberately not here: it already means the system
/// volume and the instant path owns that meaning.
/// </summary>
public static class VoiceGrammar
{
    private static readonly HashSet<string> Sleep = new(StringComparer.Ordinal)
    {
        "sleep", "jarvis sleep", "go to sleep", "go to sleep jarvis", "نام", "جارفس نام", "اذهب للنوم", "روح نام", "اسكت مؤقتا", "اسكت موقتا",
    };

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "stop", "stop talking", "be quiet", "shut up", "اسكت", "كفايه", "كفاية", "ستوب", "وقف الكلام", "بس",
    };

    private static readonly HashSet<string> Mute = new(StringComparer.Ordinal)
    {
        "mute microphone", "mute the microphone", "mute the mic", "mute mic", "اكتم المايك", "اكتم الميكروفون", "اقفل المايك", "اقفل الميكروفون",
    };

    private static readonly Regex Punctuation = new(@"[\p{P}\p{S}\u200E\u200F\u202A-\u202E\u2066-\u2069\uFEFF]+", RegexOptions.CultureInvariant);

    /// <summary>Lower-cases, removes punctuation and direction marks, folds Arabic letter variants and collapses spaces.</summary>
    public static string Normalize(string text)
    {
        var lowered = Punctuation.Replace(text.Trim().ToLowerInvariant(), " ");
        var builder = new StringBuilder(lowered.Length);
        foreach (var c in lowered)
        {
            switch (c)
            {
                case 'أ' or 'إ' or 'آ' or 'ٱ':
                    builder.Append('ا');
                    break;
                case 'ى' or 'ی':
                    builder.Append('ي');
                    break;
                case 'ک':
                    builder.Append('ك');
                    break;
                case 'ـ':
                    break;
                case >= 'ً' and <= 'ٟ':
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        return Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
    }

    public static VoiceCommand Match(string transcript)
    {
        var text = Normalize(transcript);
        var withoutName = StripWakeName(text);
        foreach (var candidate in new[] { text, withoutName })
        {
            if (Sleep.Contains(candidate))
            {
                return VoiceCommand.Sleep;
            }

            if (Mute.Contains(candidate))
            {
                return VoiceCommand.MuteMicrophone;
            }

            if (Stop.Contains(candidate))
            {
                return VoiceCommand.StopSpeaking;
            }
        }

        return VoiceCommand.None;
    }

    /// <summary>Removes a leading wake name ("Jarvis", "جارفس") that STT kept, so "Jarvis open Calculator" is "open Calculator".</summary>
    public static string StripWakeName(string normalized)
    {
        foreach (var name in new[] { "jarvis", "جارفس", "جارفيس", "جاريس", "جارفز" })
        {
            if (normalized.Equals(name, StringComparison.Ordinal))
            {
                return string.Empty;
            }

            if (normalized.StartsWith(name + " ", StringComparison.Ordinal))
            {
                return normalized[(name.Length + 1)..].Trim();
            }
        }

        return normalized;
    }

    /// <summary>
    /// The text to give the Brain: what the owner said, with only the decoration of speech recognition removed (invisible direction
    /// and zero-width marks, no-break spaces, line breaks, quotes added around the sentence, a leading dash or ellipsis, a leading wake
    /// name). Words, spelling, case, digits, addresses, paths and package names are left exactly as heard, so the same sentence typed
    /// or spoken reaches the same router.
    /// </summary>
    public static string ForBrain(string transcript)
    {
        var builder = new StringBuilder(transcript.Length);
        foreach (var c in transcript)
        {
            if (c is '\u200B' or '\u200C' or '\u200D' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF' or '\u00AD' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            {
                continue;
            }

            builder.Append(c is '\u00A0' or '\u202F' or '\r' or '\n' or '\t' ? ' ' : c);
        }

        var text = Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
        // Quotes or brackets that wrap the whole sentence are display decoration, not part of the command.
        while (text.Length > 1 && IsWrapper(text[0], text[^1]))
        {
            text = text[1..^1].Trim();
        }

        text = text.TrimStart('-', '–', '—', '•', '…', '.', ' ');
        var stripped = false;
        foreach (var name in new[] { "jarvis", "جارفس", "جارفيس" })
        {
            if (text.StartsWith(name, StringComparison.OrdinalIgnoreCase) && (text.Length == name.Length || !char.IsLetter(text[name.Length])))
            {
                text = text[name.Length..].TrimStart(' ', ',', '،', ':', '.', '-');
                stripped = true;
                break;
            }
        }

        // A recognizer's near-miss of the name ("Jha'ar tiz", "Grat. Jarvis") is decoration too, within a small bound.
        return (stripped ? text : WakeNameMatcher.Strip(text)).Trim();
    }

    private static bool IsWrapper(char first, char last) =>
        (first, last) is ('"', '"') or ('\'', '\'') or ('“', '”') or ('«', '»') or ('‘', '’') or ('(', ')') or ('[', ']');
    public static bool IsArabic(string text)
    {
        var arabic = 0;
        var latin = 0;
        foreach (var c in text)
        {
            if (c is >= '؀' and <= 'ۿ')
            {
                arabic++;
            }
            else if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
            {
                latin++;
            }
        }

        return arabic > 0 && arabic >= latin / 2;
    }
}

/// <summary>
/// How a reply is said aloud: short by default. Markdown and links are removed, a list or a long answer is summarized and the rest is
/// left for the screen. The text responses of Desktop and Telegram are not changed by this.
/// </summary>
public static class VoiceReplyShaper
{
    private static readonly Regex Markdown = new(@"[*_`#>]+|\[[^\]]*\]\([^)]*\)", RegexOptions.CultureInvariant);
    private static readonly Regex Url = new(@"https?://\S+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Sentence = new(@"(?<=[\.\!\?؟۔])\s+", RegexOptions.CultureInvariant);

    public static string Shape(string reply, int maxCharacters = 220)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return string.Empty;
        }

        var arabic = VoiceGrammar.IsArabic(reply);
        var text = Url.Replace(reply, arabic ? "رابط" : "a link");
        text = Markdown.Replace(text, string.Empty);
        var lines = text.Replace("\r", string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.TrimStart('-', '•', '·', '*', ' ').Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0)
        {
            return string.Empty;
        }

        var more = arabic ? "والتفاصيل على الشاشة." : "The details are on the screen.";
        if (lines.Count >= 5)
        {
            // A list: say how many and the first few, never the whole list.
            var head = string.Join(arabic ? "، " : ", ", lines.Skip(1).Take(3).Select(l => Clip(l, 40)));
            var intro = Clip(lines[0], 80).TrimEnd(':', '.', '،');
            return arabic
                ? $"{intro}. {lines.Count - 1} نتيجة. أولها: {head}. {more}"
                : $"{intro}. {lines.Count - 1} items. The first ones are: {head}. {more}";
        }

        var joined = string.Join(" ", lines);
        if (joined.Length <= maxCharacters)
        {
            return joined;
        }

        var chosen = new StringBuilder();
        foreach (var part in Sentence.Split(joined))
        {
            if (chosen.Length + part.Length + 1 > maxCharacters && chosen.Length > 0)
            {
                break;
            }

            chosen.Append(chosen.Length == 0 ? string.Empty : " ").Append(part);
        }

        var result = chosen.ToString();
        if (result.Length > maxCharacters)
        {
            result = result[..maxCharacters].TrimEnd();
        }

        return result.TrimEnd() + " " + more;
    }

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..length].TrimEnd() + "…";

    /// <summary>Splits shaped text into short pieces so the first audio starts early.</summary>
    public static IReadOnlyList<string> Chunks(string text, int maxCharacters = 160)
    {
        var chunks = new List<string>();
        var current = new StringBuilder();
        foreach (var sentence in Sentence.Split(text))
        {
            if (current.Length > 0 && current.Length + sentence.Length + 1 > maxCharacters)
            {
                chunks.Add(current.ToString());
                current.Clear();
            }

            current.Append(current.Length == 0 ? string.Empty : " ").Append(sentence.Trim());
        }

        if (current.Length > 0)
        {
            chunks.Add(current.ToString());
        }

        return chunks;
    }
}