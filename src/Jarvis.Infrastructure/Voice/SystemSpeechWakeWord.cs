using System.Speech.Recognition;
using Jarvis.Voice;

namespace Jarvis.Infrastructure.Voice;

/// <summary>
/// Wake word with the speech recognizer that ships with Windows (System.Speech), entirely local and used only on a short utterance
/// that the VAD already found. The recognizer is given the wake phrase among many other common words, so it has to choose rather than
/// accepting any sound as the phrase, and a confidence floor applies. If Windows has no recognizer for the phrase language, the
/// provider reports itself unavailable and push-to-talk remains the way in. No audio ever leaves the machine from here.
/// </summary>
public sealed class SystemSpeechWakeWordProvider : IWakeWordProvider, IDisposable
{
    private static readonly string[] Decoys =
    [
        "hello", "hey", "computer", "open", "close", "play", "stop", "music", "what", "time", "weather", "yes", "no", "okay", "thanks",
        "please", "the", "and", "call", "send", "start", "turn", "on", "off", "volume", "next", "back", "help", "good", "morning", "night",
        "battery", "search", "find", "show", "me", "can", "you", "where", "how", "now", "today", "tomorrow", "light", "door", "phone",
    ];

    private readonly object _gate = new();
    private readonly double _minimumConfidence;
    private SpeechRecognitionEngine? _engine;
    private string _phrase = "Jarvis";
    private bool _unavailable;
    private string? _builtFor;

    public SystemSpeechWakeWordProvider(double minimumConfidence = 0.6)
    {
        _minimumConfidence = minimumConfidence;
        _unavailable = FindRecognizer(_phrase) is null;
    }

    public string Name => "windows-speech";

    public string Phrase => _phrase;

    public ComponentHealth Health => _unavailable ? ComponentHealth.Unavailable : ComponentHealth.Ready;

    public void Configure(string phrase)
    {
        lock (_gate)
        {
            var next = string.IsNullOrWhiteSpace(phrase) ? "Jarvis" : phrase.Trim();
            if (next == _phrase)
            {
                return;
            }

            _phrase = next;
            _engine?.Dispose();
            _engine = null;
            _builtFor = null;
            _unavailable = FindRecognizer(next) is null;
        }
    }

    public Task<WakeResult> DetectAsync(byte[] segment, CancellationToken cancellationToken) =>
        Task.Run(() => Detect(segment), cancellationToken);

    private WakeResult Detect(byte[] segment)
    {
        lock (_gate)
        {
            try
            {
                if (!EnsureEngine())
                {
                    return new WakeResult(false, 0);
                }

                using var stream = new MemoryStream(segment, writable: false);
                _engine!.SetInputToAudioStream(
                    stream, new System.Speech.AudioFormat.SpeechAudioFormatInfo(VoiceAudio.CaptureRate, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
                var result = _engine.Recognize(TimeSpan.FromSeconds(4));
                var text = result?.Text ?? string.Empty;
                var hit = result is not null && (string.Equals(text, _phrase, StringComparison.OrdinalIgnoreCase) || WakeNameMatcher.IsNear(text, _phrase)) && result.Confidence >= _minimumConfidence;
                return new WakeResult(hit, result?.Confidence ?? 0);
            }
            catch (Exception failure) when (failure is InvalidOperationException or ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
            {
                _unavailable = true;
                return new WakeResult(false, 0);
            }
        }
    }

    private bool EnsureEngine()
    {
        if (_engine is not null && _builtFor == _phrase)
        {
            return true;
        }

        _engine?.Dispose();
        var info = FindRecognizer(_phrase);
        if (info is null)
        {
            _unavailable = true;
            return false;
        }

        var engine = new SpeechRecognitionEngine(info);
        var choices = new Choices(_phrase);
        foreach (var decoy in Decoys)
        {
            choices.Add(decoy);
        }

        engine.LoadGrammar(new Grammar(new GrammarBuilder(choices) { Culture = info.Culture }));
        _engine = engine;
        _builtFor = _phrase;
        _unavailable = false;
        return true;
    }

    /// <summary>The installed recognizer that matches the script of the phrase (Arabic phrase: an Arabic recognizer, otherwise English).</summary>
    private static RecognizerInfo? FindRecognizer(string phrase)
    {
        try
        {
            var arabic = phrase.Any(c => c is >= '؀' and <= 'ۿ');
            return SpeechRecognitionEngine.InstalledRecognizers()
                .FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == (arabic ? "ar" : "en"));
        }
        catch (Exception failure) when (failure is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _engine?.Dispose();
            _engine = null;
        }
    }
}