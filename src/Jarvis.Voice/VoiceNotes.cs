namespace Jarvis.Voice;

/// <summary>Optional capability: transcribe an audio file in a container format (an OGG/Opus voice note) without decoding it locally.</summary>
public interface IFileSttProvider
{
    Task<SttResult> TranscribeFileAsync(byte[] audio, string fileName, string contentType, SttOptions options, CancellationToken cancellationToken);
}

public sealed record VoiceNoteResult(bool Ok, string? Transcript, string? Reply, string? Problem);

/// <summary>
/// The transport seam for a voice note sent over Telegram: bounded audio in, the transcript through the same Brain, the answer back as
/// text (and optionally as speech by the caller). It holds no voice logic of its own: it is the same speech provider and the same
/// turn as the microphone path. Enabling it in the Telegram transport is a small separate step.
/// </summary>
public sealed class VoiceNoteService(IFileSttProvider stt, IVoiceBrainPort brain, int maxBytes = 5 * 1024 * 1024)
{
    public async Task<VoiceNoteResult> HandleAsync(byte[] audio, string fileName, string contentType, string language, CancellationToken cancellationToken)
    {
        if (audio.Length == 0 || audio.Length > maxBytes)
        {
            Array.Clear(audio);
            return new VoiceNoteResult(false, null, null, "The voice note is empty or too long.");
        }

        try
        {
            var heard = await stt.TranscribeFileAsync(audio, fileName, contentType, new SttOptions(language), cancellationToken);
            var text = heard.Text.Trim();
            if (text.Length == 0)
            {
                return new VoiceNoteResult(false, null, null, "I could not hear anything in that voice note.");
            }

            var turn = await brain.RunTurnAsync(VoiceGrammar.ForBrain(text), cancellationToken);
            return new VoiceNoteResult(!turn.Failed, text, turn.Text, turn.Failed ? "The command could not be completed." : null);
        }
        catch (VoiceProviderException)
        {
            return new VoiceNoteResult(false, null, null, "Speech recognition is not available right now.");
        }
        finally
        {
            Array.Clear(audio);
        }
    }
}