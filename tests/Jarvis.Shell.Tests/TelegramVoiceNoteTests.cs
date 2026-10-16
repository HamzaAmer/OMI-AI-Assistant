using Jarvis.Brain;
using Jarvis.Infrastructure.Telegram;
using Jarvis.Voice;

namespace Jarvis.Shell.Tests;

/// <summary>
/// Telegram voice notes through the real transport, Brain, router, tools and approvals with a fake Telegram file source and a fake
/// speech-to-text provider. Nothing contacts Telegram or a speech service, and no credit is spent.
/// </summary>
[Collection("LatencySensitive")]
public class TelegramVoiceNoteTests
{
    private sealed class FakeStt : IFileSttProvider
    {
        public readonly Queue<string> Script = new();
        public int Calls;
        public Exception? Throws;
        public byte[]? LastAudio;
        public string? LastContentType;
        public string? LastFileName;
        public SttOptions? LastOptions;

        public Task<SttResult> TranscribeFileAsync(byte[] audio, string fileName, string contentType, SttOptions options, CancellationToken cancellationToken)
        {
            Calls++;
            LastAudio = audio;
            LastContentType = contentType;
            LastFileName = fileName;
            LastOptions = options;
            if (Throws is not null)
            {
                throw Throws;
            }

            return Task.FromResult(new SttResult(Script.Count > 0 ? Script.Dequeue() : string.Empty, "ar"));
        }
    }

    private static TelegramUpdate Note(long updateId, string uniqueId = "uid-1", int seconds = 4, long size = 20_000) =>
        new(updateId, new TelegramMessage(RuntimeFixture.Owner, RuntimeFixture.Owner, true, null)
        {
            Voice = new TelegramVoice("file-" + uniqueId, uniqueId, seconds, size, "audio/ogg"),
        }, null);

    private static (RuntimeFixture F, FakeStt Stt) Make(Func<string, bool>? fail = null)
    {
        var f = RuntimeFixture.Create();
        var stt = new FakeStt();
        f.VoiceNotes = new TelegramVoiceNotes(stt, new SpeechLexicon());
        f.StartRuntime(fail: fail);
        f.Registry.Register(
        [
            new ToolDefinition(
                "get_system_controls", "Fake system read.", [], ToolSafety.ReadOnlySafe,
                (_, _) => Task.FromResult(ToolResult.Ok(new { battery = new { percent = 80, charging = false, onAcPower = true } })),
                _ => "Read the system"),
            new ToolDefinition(
                "set_brightness", "Fake display brightness.",
                [new ToolParameter("percent", "0-100.", ToolParameterKind.Integer, false, Min: 0, Max: 100),
                    new ToolParameter("change", "-100..100.", ToolParameterKind.Integer, false, Min: -100, Max: 100)],
                ToolSafety.LowRiskAction,
                (args, _) =>
                {
                    lock (f.Executed) { f.Executed.Add("brightness:change:" + args.GetInt("change")); }
                    return Task.FromResult(ToolResult.Ok(new { status = "success", state = "Brightness 55%" }));
                },
                _ => "Change brightness"),
            new ToolDefinition(
                "power_action", "Fake power.", [new ToolParameter("action", "a", ToolParameterKind.String, true, 10)],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    lock (f.Executed) { f.Executed.Add("power:" + args.GetString("action")); }
                    return Task.FromResult(ToolResult.Ok(new { status = "success" }));
                },
                args => "Power: " + args.GetString("action")),
        ]);
        return (f, stt);
    }

    [Fact]
    public async Task A_voice_note_is_downloaded_transcribed_by_the_shared_provider_and_answered_locally_with_no_model()
    {
        var (f, stt) = Make(fail: _ => true);
        await using var _f = f;
        stt.Script.Enqueue("شن نسبة البطارية؟");

        await f.Transport.HandleAsync(Note(1), default);

        Assert.Equal(1, f.Api.Downloads);
        Assert.Equal(1, stt.Calls);
        Assert.Equal(("voice.ogg", "audio/ogg"), (stt.LastFileName, stt.LastContentType));
        Assert.Equal("auto", stt.LastOptions!.Language);
        Assert.Contains(f.Api.Sent, m => m.Text.StartsWith("🎙", StringComparison.Ordinal) && m.Text.Contains("البطارية"));
        Assert.Contains("80", f.LastTelegramText);
        Assert.Empty(f.Llm.UserTexts);
    }

    [Fact]
    public async Task The_lexicon_is_applied_and_a_brightness_voice_note_uses_the_existing_tool()
    {
        var (f, stt) = Make(fail: _ => true);
        await using var _f = f;
        stt.Script.Enqueue("نقص ضي الشاشة 15%");

        await f.Transport.HandleAsync(Note(2), default);

        Assert.Equal(["brightness:change:-15"], f.Executed);
        Assert.Empty(f.Llm.UserTexts);

        // The shared lexicon corrects the assistant name inside the sentence before it reaches the Brain.
        stt.Script.Enqueue("شن نكمل في جارفس");
        await f.Transport.HandleAsync(Note(3, "uid-2"), default);
        Assert.Contains(f.Api.Sent, m => m.Text == "🎙 شن نكمل في JARVIS");
    }

    [Fact]
    public async Task A_model_question_in_a_voice_note_uses_the_provider_path_and_the_reply_is_text()
    {
        var (f, stt) = Make();
        await using var _f = f;
        stt.Script.Enqueue("اشرح لي الفرق بين RAM و ROM");

        await f.Transport.HandleAsync(Note(4), default);

        Assert.Single(f.Llm.UserTexts);
        Assert.Contains("from model", f.LastTelegramText);
    }

    [Fact]
    public async Task A_protected_power_voice_note_waits_for_the_telegram_approval_and_a_spoken_yes_never_approves()
    {
        var (f, stt) = Make(fail: _ => true);
        await using var _f = f;
        stt.Script.Enqueue("حط الكمبيوتر سليب");

        var turn = f.Transport.HandleAsync(Note(5), default);
        await ShellRig.Until(() => f.Api.Sent.Any(m => m.Buttons is { Count: > 0 }), 15);

        Assert.Empty(f.Executed);
        // A second voice note that only says yes is just another command: it cannot answer the approval.
        stt.Script.Enqueue("نعم موافق");
        await f.Transport.HandleAsync(Note(6, "uid-yes"), default);
        Assert.Empty(f.Executed);

        var approve = f.Api.Sent.Last(m => m.Buttons is { Count: > 0 }).Buttons![0].Data;
        await f.TelegramPresses(approve);
        await turn;
        Assert.Equal(["power:sleep"], f.Executed);
    }

    [Fact]
    public async Task Failures_are_answered_with_short_fixed_sentences_and_never_leak_provider_or_telegram_text()
    {
        var (f, stt) = Make(fail: _ => true);
        await using var _f = f;

        f.Api.DownloadFails = new HttpRequestException("https://api.telegram.org/file/bot123:SECRET/voice.oga");
        await f.Transport.HandleAsync(Note(7, "uid-a"), default);
        Assert.Equal("ما قدرتش نحمل الرسالة الصوتية. حاول مرة ثانية.", f.LastTelegramText);
        Assert.Equal(0, stt.Calls);

        f.Api.DownloadFails = null;
        stt.Throws = new VoiceProviderException(VoiceFailureKind.ProviderUnavailable, "RAW PROVIDER BODY sk-123", 503);
        await f.Transport.HandleAsync(Note(8, "uid-b"), default);
        Assert.Equal("ما قدرتش نفهم الرسالة الصوتية حالياً. حاول مرة ثانية بعد شوية.", f.LastTelegramText);

        stt.Throws = new VoiceProviderException(VoiceFailureKind.UnsupportedAudio, "RAW", 422);
        await f.Transport.HandleAsync(Note(9, "uid-c"), default);
        Assert.Equal("صيغة الرسالة الصوتية غير مدعومة حالياً.", f.LastTelegramText);

        stt.Throws = null;
        await f.Transport.HandleAsync(Note(10, "uid-d"), default);
        Assert.Equal("ما سمعت شي واضح في الرسالة الصوتية.", f.LastTelegramText);
        Assert.DoesNotContain(f.Api.Sent, m => m.Text.Contains("SECRET") || m.Text.Contains("RAW") || m.Text.Contains("sk-"));
    }

    [Fact]
    public async Task An_oversized_or_overlong_note_is_rejected_before_any_download_or_transcription()
    {
        var (f, stt) = Make(fail: _ => true);
        await using var _f = f;

        await f.Transport.HandleAsync(Note(11, "uid-big", size: 6 * 1024 * 1024), default);
        await f.Transport.HandleAsync(Note(12, "uid-long", seconds: 600), default);

        Assert.Equal(0, f.Api.Downloads);
        Assert.Equal(0, stt.Calls);
        Assert.Equal(2, f.Api.Sent.Count(m => m.Text.Contains("طويلة جداً")));
    }

    [Fact]
    public async Task A_redelivered_update_or_the_same_file_is_transcribed_and_executed_only_once()
    {
        var (f, stt) = Make(fail: _ => true);
        await using var _f = f;
        stt.Script.Enqueue("نقص ضي الشاشة 15%");

        await f.Transport.HandleAsync(Note(20, "uid-same"), default);
        await f.Transport.HandleAsync(Note(20, "uid-same"), default);
        await f.Transport.HandleAsync(Note(21, "uid-same"), default);

        Assert.Equal(1, stt.Calls);
        Assert.Equal(1, f.Api.Downloads);
        Assert.Single(f.Executed);
    }

    [Fact]
    public async Task The_audio_buffer_is_cleared_after_transcription_and_nothing_is_written_to_the_profile_folder()
    {
        var (f, stt) = Make(fail: _ => true);
        await using var _f = f;
        stt.Script.Enqueue("شن نسبة البطارية؟");
        var before = Audio(f.Directory);

        await f.Transport.HandleAsync(Note(30), default);

        Assert.All(stt.LastAudio!, b => Assert.Equal(0, b));
        Assert.Equal(before, Audio(f.Directory));
    }

    // Any audio-like file anywhere in the profile would be a leaked recording.
    private static int Audio(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Count(p => p.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".oga", StringComparison.OrdinalIgnoreCase)
                || p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".opus", StringComparison.OrdinalIgnoreCase)
                || p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task Text_messages_are_unchanged_and_a_voice_note_without_voice_support_gets_a_safe_reply()
    {
        await using var f = RuntimeFixture.Create();
        f.StartRuntime();

        await f.TelegramSays("احفظ أني نفضل العربية");
        Assert.Equal("حفظتها. بنستخدم العربية كلغتك المفضلة.", f.LastTelegramText);

        await f.Transport.HandleAsync(Note(40), default);
        Assert.Equal("ما قدرتش نفهم الرسالة الصوتية حالياً.", f.LastTelegramText);
        Assert.Equal(0, f.Api.Downloads);
    }
}
