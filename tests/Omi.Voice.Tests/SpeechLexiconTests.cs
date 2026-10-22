using Omi.Voice;

namespace Omi.Voice.Tests;

public class SpeechLexiconTests
{
    private static string TempFile(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), "omi-lex-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void Defaults_correct_how_the_assistant_name_is_written_and_nothing_else()
    {
        var lexicon = new SpeechLexicon();

        Assert.Equal("شن نكمل في OMI", lexicon.Apply("شن نكمل في اومي"));
        Assert.Equal("افتح Calculator", lexicon.Apply("افتح Calculator"));
        Assert.Equal(1, lexicon.Applications);
    }

    [Fact]
    public void A_rule_replaces_whole_words_only_and_never_part_of_a_longer_word()
    {
        var path = TempFile("[{\"heard\":\"كروم\",\"write\":\"Chrome\"}]");
        try
        {
            var lexicon = new SpeechLexicon(path);

            Assert.Equal("افتح Chrome", lexicon.Apply("افتح كروم"));
            Assert.Equal("افتح كرومبيت", lexicon.Apply("افتح كرومبيت"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_lexicon_is_bounded_and_a_damaged_or_hostile_file_leaves_only_the_defaults()
    {
        var path = TempFile("{ not json");
        try
        {
            Assert.Equal(new SpeechLexicon().Rules.Count, new SpeechLexicon(path).Rules.Count);

            var many = string.Join(",", Enumerable.Range(0, 500).Select(i => "{\"heard\":\"w" + i + "\",\"write\":\"x\"}"));
            File.WriteAllText(path, "[" + many + ",{\"heard\":\"" + new string('a', 200) + "\",\"write\":\"y\"}]");
            var lexicon = new SpeechLexicon(path);

            Assert.Equal(SpeechLexicon.MaxRules, lexicon.Rules.Count);
            Assert.DoesNotContain(lexicon.Rules, r => r.Heard.Length > SpeechLexicon.MaxLength);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_substitution_never_interprets_dollar_signs()
    {
        var path = TempFile("[{\"heard\":\"سعر\",\"write\":\"$1 price\"}]");
        try
        {
            Assert.Equal("شن $1 price الدولار", new SpeechLexicon(path).Apply("شن سعر الدولار"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Arabic_and_english_transcripts_are_preserved_when_no_rule_applies()
    {
        var lexicon = new SpeechLexicon();

        Assert.Equal("نقص ضي الشاشة 15%", lexicon.Apply("نقص ضي الشاشة 15%"));
        Assert.Equal("what is my battery level", lexicon.Apply("what is my battery level"));
        Assert.Equal(0, lexicon.Applications);
    }
}
