using System.Text;

namespace Omi.Voice;

/// <summary>
/// Comparison forms for spoken text: a skeleton that survives dialect and recognizer noise, and a bounded similarity. Used only to
/// recognize how a recognizer wrote the wake name; it is never used to guess a command.
/// </summary>
internal static class SpeechSkeleton
{
    private static readonly string[] Interrogatives =
    [
        "شن", "شني", "شنو", "شل", "شلون", "شي", "شنهو", "شنوه", "ايش", "وش", "شو", "شا", "ما", "ماهو", "ماهي", "هل", "what", "whats", "is", "the", "my", "of", "me",
    ];

    /// <summary>
    /// A comparison form that survives dialect and recognizer noise: lower case, Arabic variants and emphatics folded, weak letters,
    /// the article, question words and repeated letters removed. Latin words keep their first letter and lose inner vowels.
    /// </summary>
    internal static string Skeleton(string text)
    {
        var tokens = VoiceGrammar.Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var builder = new StringBuilder();
        foreach (var raw in tokens)
        {
            if (Array.IndexOf(Interrogatives, raw) >= 0)
            {
                continue;
            }

            var token = raw;
            if (token.Length > 3 && token.StartsWith("ال", StringComparison.Ordinal))
            {
                token = token[2..];
            }

            var firstOfWord = true;
            foreach (var c in token)
            {
                var m = Fold(c);
                if (m == '\0')
                {
                    firstOfWord = false;
                    continue;
                }

                if (IsLatinVowel(m) && !firstOfWord)
                {
                    continue;
                }

                firstOfWord = false;
                if (builder.Length > 0 && builder[^1] == m)
                {
                    continue;
                }

                builder.Append(m);
            }
        }

        return builder.ToString();
    }

    private static bool IsLatinVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'w';

    private static char Fold(char c) => c switch
    {
        // weak letters and the feminine ending carry no consonant
        'ا' or 'و' or 'ي' or 'ى' or 'ء' or 'ؤ' or 'ئ' or 'ة' or 'ه' or 'ع' or '\'' => '\0',
        'ط' => 'ت',
        'ص' or 'ث' => 'س',
        'ض' => 'د',
        'ظ' or 'ذ' => 'ز',
        'ق' or 'غ' => 'غ',
        'ك' => 'ك',
        'v' => 'f',
        'p' => 'b',
        'c' or 'q' => 'k',
        'z' => 's',
        _ when char.IsLetterOrDigit(c) => c,
        _ => '\0',
    };

    /// <summary>1 − edit distance / length, but zero when more than two letters differ.</summary>
    internal static double Similarity(string a, string b)
    {
        var distance = Distance(a, b);
        var longest = Math.Max(a.Length, b.Length);
        if (distance > 2)
        {
            return 0;
        }

        return 1.0 - (double)distance / longest;
    }

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}

/// <summary>Bounded tolerance for how a recognizer writes the wake name. It is never used to start listening from arbitrary words.</summary>
public static class WakeNameMatcher
{
    private static readonly string[] Names = ["omi", "اومي"];

    /// <summary>True when the text is the wake name or a near-miss of it (the first letter must agree).</summary>
    public static bool IsNear(string text, string phrase = "Omi")
    {
        var plain = VoiceGrammar.Normalize(text).Replace(" ", string.Empty);
        if (plain.Length > 6 && (plain.StartsWith("omi", StringComparison.Ordinal) || plain.StartsWith("اومي", StringComparison.Ordinal)))
        {
            // The name with something glued on is a different word, not a mis-heard name.
            return false;
        }

        var spoken = Core(VoiceGrammar.Normalize(text));
        if (spoken.Length < 2)
        {
            return false;
        }

        foreach (var name in Names.Append(VoiceGrammar.Normalize(phrase)))
        {
            var target = Core(VoiceGrammar.Normalize(name));
            // A name this short ("Omi" is two consonants) has no room for a near-miss: its skeleton must match exactly.
            if (target.Length >= 2 && spoken[0] == target[0] && (target.Length >= 3 ? SpeechSkeleton.Similarity(spoken, target) >= 0.7 : spoken == target))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Removes a leading wake name or near-miss ("Jha'ar tiz", "Grat. Omi") from an already normalized sentence, taking up to three
    /// leading words as the name. Returns the sentence unchanged when no name is found.
    /// </summary>
    public static string Strip(string transcript, string phrase = "Omi")
    {
        var words = System.Text.RegularExpressions.Regex.Matches(transcript, @"\S+");
        var limit = Math.Min(3, words.Count);
        for (var take = limit; take >= 1; take--)
        {
            var head = string.Join(' ', words.Take(take).Select(w => w.Value));
            if (IsNear(head, phrase))
            {
                return Rest(transcript, words[take - 1]);
            }
        }

        // A short mis-heard word before an exact name: "Grat. Omi".
        if (words.Count >= 2 && words[0].Value.Length <= 6 && IsNear(words[1].Value, phrase) && !Verbs.Contains(words[0].Value.ToLowerInvariant()))
        {
            return Rest(transcript, words[1]);
        }

        return transcript;
    }

    private static string Rest(string text, System.Text.RegularExpressions.Match last) =>
        text[(last.Index + last.Length)..].TrimStart(' ', ',', '،', ':', '.', '-');
    private static readonly HashSet<string> Verbs = new(StringComparer.Ordinal)
    {
        "open", "close", "play", "pause", "stop", "next", "show", "tell", "ask", "what", "list", "find", "set", "mute",
    };

    private static string Core(string normalized) => SpeechSkeleton.Skeleton(normalized.Replace(" ", string.Empty).Replace("jh", "j"));
}
