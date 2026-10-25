using Omi.Voice;
using Omi.Infrastructure.Voice;

namespace Omi.Infrastructure.Tests;

public class LocalVoiceFallbackTests
{
    private sealed class Scripted(string name, Func<CancellationToken, Task<AudioClip>> run) : ITtsProvider
    {
        public int Calls;
        public string Name => name;
        public ComponentHealth Health => ComponentHealth.Ready;

        public Task<AudioClip> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return run(cancellationToken);
        }
    }

    private static readonly AudioClip Local = new([1, 0], 16000);
    private static readonly AudioClip Windows = new([2, 0], 16000);
    private static readonly TtsOptions English = new("en", null, 1.0);

    [Fact]
    public async Task A_working_local_server_is_used_and_the_windows_voice_is_not_touched()
    {
        var local = new Scripted("local", _ => Task.FromResult(Local));
        var windows = new Scripted("windows", _ => Task.FromResult(Windows));

        var clip = await new LocalFirstTtsProvider(local, windows, TimeSpan.FromSeconds(5)).SynthesizeAsync("hi", English, CancellationToken.None);

        Assert.Same(Local, clip);
        Assert.Equal(0, windows.Calls);
    }

    [Fact]
    public async Task A_stopped_server_falls_back_at_once_and_is_then_skipped_for_a_while()
    {
        var local = new Scripted("local", _ => throw new HttpRequestException("refused"));
        var windows = new Scripted("windows", _ => Task.FromResult(Windows));
        var provider = new LocalFirstTtsProvider(local, windows, TimeSpan.FromSeconds(5));

        Assert.Same(Windows, await provider.SynthesizeAsync("one", English, CancellationToken.None));
        Assert.Same(Windows, await provider.SynthesizeAsync("two", English, CancellationToken.None));

        Assert.Equal(1, local.Calls);
        Assert.Equal(2, windows.Calls);
    }

    [Fact]
    public async Task A_server_slower_than_the_deadline_is_cancelled_and_the_windows_voice_answers()
    {
        var local = new Scripted("local", async ct => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return Local; });
        var windows = new Scripted("windows", _ => Task.FromResult(Windows));

        var clip = await new LocalFirstTtsProvider(local, windows, TimeSpan.FromMilliseconds(150)).SynthesizeAsync("hi", English, CancellationToken.None);

        Assert.Same(Windows, clip);
    }

    [Fact]
    public async Task The_callers_own_cancel_is_not_swallowed_into_a_fallback()
    {
        var local = new Scripted("local", async ct => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return Local; });
        var windows = new Scripted("windows", _ => Task.FromResult(Windows));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new LocalFirstTtsProvider(local, windows, TimeSpan.FromSeconds(30)).SynthesizeAsync("hi", English, cancel.Token));

        Assert.Equal(0, windows.Calls);
    }

    [Theory]
    [InlineData("windows", "windows")]
    [InlineData("system", "windows")]
    [InlineData("local", "openai-compatible")]
    [InlineData(null, "elevenlabs")]
    public void The_tts_provider_name_is_read_from_the_environment(string? value, string expected)
    {
        var settings = VoiceProviderSettings.Load(name => name == "OMI_VOICE_TTS_PROVIDER" ? value : null);

        Assert.Equal(expected, settings.TtsProvider);
    }

    [Fact]
    public void A_loopback_voice_server_gets_the_windows_voice_behind_it_and_a_remote_one_does_not()
    {
        var local = VoiceProviderSettings.Load(name => name switch { "OMI_VOICE_TTS_PROVIDER" => "local", "OMI_VOICE_BASE_URL" => "http://127.0.0.1:3900/v1", "OMI_VOICE_API_KEY" => "local", _ => null });
        var remote = local with { Tts = local.Tts with { BaseUrl = "https://api.groq.com/openai/v1" } };
        using var http = new HttpClient();

        Assert.Equal("openai-compatible", new ConfiguredTtsProvider(() => local, http).Name);
        // The wrapper reports the local server as ready (the Windows voice stands behind it); a remote service keeps its own health.
        Assert.Equal(ComponentHealth.Ready, new ConfiguredTtsProvider(() => local, http).Health);
        Assert.NotEqual(ComponentHealth.Ready, new ConfiguredTtsProvider(() => remote with { Tts = remote.Tts with { ApiKey = string.Empty } }, http).Health);
    }
}
