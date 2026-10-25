using Omi.Voice;
using System.Speech.Synthesis;

namespace Omi.Infrastructure.Voice;

/// <summary>
/// The speech synthesizer that ships with Windows (System.Speech): offline, no key, no install, no warm-up, so it is always there. Its
/// quality is plain; it is the choice when no better voice is configured and the safety net behind a local voice server that may be
/// stopped or too slow. A language with no installed Windows voice is refused instead of being read badly.
/// </summary>
public sealed class WindowsTtsProvider : ITtsProvider
{
    private const int MaxCharacters = 600;

    public string Name => VoiceProviderSettings.WindowsName;

    public ComponentHealth Health => ComponentHealth.Ready;

    public async Task<AudioClip> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken)
    {
        var clipped = text.Length > MaxCharacters ? text[..MaxCharacters] : text;
        var bytes = await Task.Run(() => Render(clipped, options), cancellationToken).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return WavFormat.Read(bytes);
    }

    private static byte[] Render(string text, TtsOptions options)
    {
        using var synth = new SpeechSynthesizer();
        var culture = options.Language == "ar" ? "ar" : "en";
        var voice = synth.GetInstalledVoices().Where(v => v.Enabled).FirstOrDefault(v => v.VoiceInfo.Culture.TwoLetterISOLanguageName == culture);
        if (voice is null)
        {
            throw new VoiceProviderException(VoiceFailureKind.ConfigurationMissing, $"Windows has no installed '{culture}' voice.");
        }

        synth.SelectVoice(voice.VoiceInfo.Name);
        synth.Rate = (int)Math.Round((Math.Clamp(options.Rate, 0.5, 2.0) - 1.0) * 10);
        using var wav = new MemoryStream();
        synth.SetOutputToWaveStream(wav);
        synth.Speak(text);
        return wav.ToArray();
    }
}

/// <summary>
/// A local voice server first (a VoiceStudio-style service on this machine), the Windows voice when it is not running, fails or is
/// slower than the deadline, so the owner is never left without a voice. A cancel by the caller still cancels. A server that is
/// down answers in milliseconds; one that is starting or too slow for this PC costs at most the deadline once per sentence.
/// </summary>
public sealed class LocalFirstTtsProvider(ITtsProvider local, ITtsProvider fallback, TimeSpan deadline, Action<string>? log = null) : ITtsProvider
{
    // After a failure the local server is skipped for a while, so a stopped or too-slow server does not add its deadline to every sentence.
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);
    private DateTimeOffset _skipUntil;

    public string Name => local.Name;

    public ComponentHealth Health => ComponentHealth.Ready;

    public async Task<AudioClip> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow >= _skipUntil)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(deadline);
                return await local.SynthesizeAsync(text, options, limit.Token).ConfigureAwait(false);
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested && failure is not OutOfMemoryException)
            {
                _skipUntil = DateTimeOffset.UtcNow + Cooldown;
                log?.Invoke("voice: local speech server unavailable (" + failure.GetType().Name + "); using the Windows voice for a while");
            }
        }

        return await fallback.SynthesizeAsync(text, options, cancellationToken).ConfigureAwait(false);
    }
}
