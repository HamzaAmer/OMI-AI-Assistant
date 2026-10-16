using System.Collections.Concurrent;
using Jarvis.Brain;
using Jarvis.Infrastructure.Computer;
using Jarvis.Voice;

namespace Jarvis.Infrastructure.Telegram;

public enum TelegramLinkState
{
    Connecting,
    Connected,
    Disconnected,
}

/// <summary>
/// The owner's Telegram chat as a transport for the one JARVIS Brain. Only the numeric Telegram user id of the owner (in a private
/// chat) is ever served; every other update is silently ignored: no reply, no Brain turn, no tool, no machine information.
/// Text goes to the same <see cref="BrainService"/>; Approve/Deny callbacks are recorded once in the durable store and either
/// release the waiting Brain turn or, if the process restarted meanwhile, run the stored approved call through the same registry tool
/// (and so the same protected Application path). This class never touches Windows itself.
/// Every text message becomes its own command on the scheduler and is accepted at once: several can run at the same time, each with
/// its own approvals, and results are sent as each one finishes.
/// </summary>
public sealed class TelegramTransport(
    ITelegramApi api,
    long ownerUserId,
    BrainService brain,
    TelegramApprovalGate gate,
    PendingApprovalStore store,
    ToolRegistry registry,
    TimeProvider time,
    TextWriter log,
    CommandScheduler? scheduler = null,
    ComputerControl? computer = null,
    TelegramVoiceNotes? voiceNotes = null)
{
    private readonly CommandScheduler _scheduler = scheduler ?? new CommandScheduler();

    public const int MaxMessageLength = 3800;

    public const string HelpText =
        "JARVIS is here. Write to me in Arabic or English: ask about this computer, or ask me to open or close an application. " +
        "Anything that changes the computer needs your Approve tap first.\n/help shows this message.";

    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private TelegramLinkState _link = TelegramLinkState.Connecting;

    /// <summary>Whether the update loop currently reaches Telegram. Presentation only.</summary>
    public TelegramLinkState Link
    {
        get => _link;
        private set
        {
            if (_link != value)
            {
                _link = value;
                LinkChanged?.Invoke(value);
            }
        }
    }

    public event Action<TelegramLinkState>? LinkChanged;

    /// <summary>Long-polls Telegram until cancelled. Transient errors are logged by type only and retried with a growing pause.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        long offset = 0;
        var pause = TimeSpan.FromSeconds(1);
        log.WriteLine("Telegram polling starting.");
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // Until the link is known to be up, ask for an immediate answer: a healthy connection then shows as connected within a
                // second, instead of after a whole long poll. Once connected, long-poll as usual.
                var updates = await api.GetUpdatesAsync(offset, Link == TelegramLinkState.Connected ? 30 : 0, cancellationToken);
                Link = TelegramLinkState.Connected;
                pause = TimeSpan.FromSeconds(1);
                foreach (var update in updates)
                {
                    log.WriteLine(update.Callback is not null ? "Telegram update received (button)." : "Telegram update received (message).");
                    offset = Math.Max(offset, update.UpdateId + 1);
                    Dispatch(update, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception failure)
            {
                // Only the type is logged: messages from the HTTP stack could contain the request URL.
                Link = TelegramLinkState.Disconnected;
                log.WriteLine($"Telegram connection problem ({failure.GetType().Name}); retrying in {pause.TotalSeconds:0}s.");
                try
                {
                    await Task.Delay(pause, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                pause = TimeSpan.FromSeconds(Math.Min(pause.TotalSeconds * 2, 30));
            }
        }

        log.WriteLine("Telegram polling stopped (cancelled).");
        await _scheduler.StopAsync();
        try
        {
            await Task.WhenAll(_inFlight.Keys);
        }
        catch (Exception)
        {
            // Handlers log their own failures.
        }
    }

    /// <summary>
    /// Starts handling one update without waiting for it. A message is submitted to the scheduler before the first await, so intake
    /// is never held up by earlier commands, and a command waiting for approval never blocks the callback that resolves it.
    /// </summary>
    private void Dispatch(TelegramUpdate update, CancellationToken cancellationToken)
    {
        var task = HandleSafelyAsync(update, cancellationToken);
        _inFlight[task] = 0;
        _ = task.ContinueWith(t => _inFlight.TryRemove(t, out _), TaskScheduler.Default);
    }

    private async Task HandleSafelyAsync(TelegramUpdate update, CancellationToken cancellationToken)
    {
        try
        {
            await HandleAsync(update, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception failure)
        {
            log.WriteLine($"Could not handle a Telegram update ({failure.GetType().Name}).");
        }
    }

    /// <summary>Handles one update. For a text message it returns when that command has finished; other messages are not held up by it.</summary>
    public async Task HandleAsync(TelegramUpdate update, CancellationToken cancellationToken)
    {
        if (update.Message is { } message)
        {
            await HandleMessageAsync(message, update.UpdateId, cancellationToken);
        }
        else if (update.Callback is { } callback)
        {
            await HandleCallbackAsync(callback, cancellationToken);
        }
    }

    private async Task HandleMessageAsync(TelegramMessage message, long updateId, CancellationToken cancellationToken)
    {
        // Authorization is the numeric sender id in the owner's private chat. Usernames and display names are never looked at.
        if (message.UserId != ownerUserId || !message.IsPrivate || message.ChatId != ownerUserId)
        {
            return;
        }

        // A voice note is transcribed by the same speech provider as the microphone and then handled exactly like typed text.
        if (message.Voice is { } voice)
        {
            await HandleVoiceNoteAsync(voice, updateId, cancellationToken);
            return;
        }

        // A file the owner sends goes to the controlled inbox. Stickers and the like have no text and are ignored.
        if (message.File is { } attachment)
        {
            await ReceiveFileAsync(attachment, cancellationToken);
            return;
        }

        var text = message.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (text is "/start" or "/help" || text.StartsWith("/start@", StringComparison.Ordinal) || text.StartsWith("/help@", StringComparison.Ordinal))
        {
            await api.SendTextAsync(ownerUserId, HelpText, null, cancellationToken);
            return;
        }

        // Accepted at once. Typing in a message never answers an approval; only the buttons do.
        log.WriteLine("Telegram command submitted.");
        var command = _scheduler.Submit(token => RunCommandAsync(text, token));
        using var link = cancellationToken.Register(command.Cancel);
        await command.Completion;
        cancellationToken.ThrowIfCancellationRequested();
    }

    private readonly object _voiceGate = new();
    private readonly HashSet<string> _voiceSeen = new(StringComparer.Ordinal);
    private readonly Queue<string> _voiceOrder = new();

    // The same voice note (a Telegram redelivery of the update, or the same file again) is transcribed and executed once.
    private bool FirstTimeSeen(long updateId, string uniqueId)
    {
        lock (_voiceGate)
        {
            var keys = new[] { "u" + updateId, "f" + uniqueId };
            if (keys.Any(_voiceSeen.Contains))
            {
                return false;
            }

            foreach (var key in keys)
            {
                _voiceSeen.Add(key);
                _voiceOrder.Enqueue(key);
            }

            while (_voiceOrder.Count > 512)
            {
                _voiceSeen.Remove(_voiceOrder.Dequeue());
            }

            return true;
        }
    }

    /// <summary>
    /// A voice note: bounded download into memory, one transcription by the shared speech provider, the shared speech lexicon, then
    /// the SAME command path as a typed message (local router first, tools, policy, Telegram approvals). The audio is cleared at once.
    /// Every failure is answered with a short fixed sentence; no provider text, path or exception detail is ever sent.
    /// </summary>
    private async Task HandleVoiceNoteAsync(TelegramVoice voice, long updateId, CancellationToken cancellationToken)
    {
        if (voiceNotes is null)
        {
            await api.SendTextAsync(ownerUserId, "ما قدرتش نفهم الرسالة الصوتية حالياً.", null, cancellationToken);
            return;
        }

        if (!FirstTimeSeen(updateId, voice.UniqueId))
        {
            return;
        }

        if (voice.Size > voiceNotes.MaxBytes || voice.DurationSeconds > voiceNotes.MaxSeconds)
        {
            await api.SendTextAsync(ownerUserId, "الرسالة الصوتية طويلة جداً. ابعتها أقصر (حتى دقيقتين).", null, cancellationToken);
            return;
        }

        byte[] audio;
        try
        {
            audio = await api.DownloadBytesAsync(voice.FileId, voiceNotes.MaxBytes, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            await api.SendTextAsync(ownerUserId, "ما قدرتش نحمل الرسالة الصوتية. حاول مرة ثانية.", null, cancellationToken);
            return;
        }

        string text;
        try
        {
            if (audio.Length == 0 || audio.Length > voiceNotes.MaxBytes)
            {
                await api.SendTextAsync(ownerUserId, "ما قدرتش نحمل الرسالة الصوتية. حاول مرة ثانية.", null, cancellationToken);
                return;
            }

            var heard = await voiceNotes.Stt.TranscribeFileAsync(
                audio, "voice.ogg", string.IsNullOrWhiteSpace(voice.MimeType) ? "audio/ogg" : voice.MimeType, new SttOptions(voiceNotes.Language), cancellationToken);
            text = voiceNotes.Lexicon.Apply(heard.Text).Trim();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            log.WriteLine("Telegram voice note could not be transcribed (" + VoiceFailureText.Log(failure) + ").");
            await api.SendTextAsync(
                ownerUserId,
                VoiceFailureText.KindOf(failure) == VoiceFailureKind.UnsupportedAudio
                    ? "صيغة الرسالة الصوتية غير مدعومة حالياً."
                    : "ما قدرتش نفهم الرسالة الصوتية حالياً. حاول مرة ثانية بعد شوية.",
                null,
                cancellationToken);
            return;
        }
        finally
        {
            Array.Clear(audio);
        }

        if (text.Length == 0)
        {
            await api.SendTextAsync(ownerUserId, "ما سمعت شي واضح في الرسالة الصوتية.", null, cancellationToken);
            return;
        }

        log.WriteLine("Telegram voice note transcribed and submitted.");
        // The words that were heard are shown back in the owner private chat, so a misheard command is never a surprise.
        await api.SendTextAsync(ownerUserId, "🎙 " + text, null, cancellationToken);
        var command = _scheduler.Submit(token => RunCommandAsync(text, token));
        using var link = cancellationToken.Register(command.Cancel);
        await command.Completion;
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Stores a file the owner sent in the JARVIS inbox under a safe name. It is never opened or run; later moves and opens go through the
    /// normal computer-control policy like any other file.
    /// </summary>
    private async Task ReceiveFileAsync(TelegramFile file, CancellationToken cancellationToken)
    {
        if (computer is null)
        {
            await api.SendTextAsync(ownerUserId, "ما أقدر أحفظ الملفات هنا.", null, cancellationToken);
            return;
        }

        if (file.Size > InboxNames.MaxDownloadBytes)
        {
            await api.SendTextAsync(ownerUserId, "الملف كبير جداً. حد Telegram لتنزيل البوتات 20 ميغابايت.", null, cancellationToken);
            return;
        }

        var directory = computer.Environment.InboxDirectory;
        string destination = string.Empty;
        try
        {
            Directory.CreateDirectory(directory);
            destination = FileOperations.UniqueName(directory, InboxNames.Safe(file.FileName));
            await api.DownloadFileAsync(file.FileId, destination, cancellationToken);
            await api.SendTextAsync(
                ownerUserId,
                $"حفظت الملف «{Path.GetFileName(destination)}» في المجلد:\n{directory}\nما فتحته ولن أشغّله تلقائياً. قل لي أنقله أو أفتحه.",
                null,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            try
            {
                if (destination.Length > 0 && File.Exists(destination))
                {
                    File.Delete(destination);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // A partial download that cannot be removed now stays in the inbox.
            }

            await api.SendTextAsync(ownerUserId, "ما قدرتش أحفظ الملف.", null, cancellationToken);
        }
    }

    private async Task RunCommandAsync(string text, CancellationToken cancellationToken)
    {
        using var origin = CommandOrigin.Begin(CommandOrigin.Telegram);
        using var typing = KeepTyping(cancellationToken);
        BrainReply reply;
        try
        {
            reply = await brain.RespondAsync(text, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            await SendAsync("Something went wrong while handling that. Nothing was retried. Please try again.", cancellationToken);
            return;
        }

        await SendAsync(reply.Failed ? "⚠️ " + reply.Text : reply.Text, cancellationToken);
    }

    private async Task HandleCallbackAsync(TelegramCallback callback, CancellationToken cancellationToken)
    {
        if (callback.UserId != ownerUserId)
        {
            return;
        }

        var data = callback.Data ?? string.Empty;
        bool approve;
        if (data.StartsWith(TelegramApprovalGate.ApproveMarker, StringComparison.Ordinal))
        {
            approve = true;
        }
        else if (data.StartsWith(TelegramApprovalGate.DenyMarker, StringComparison.Ordinal))
        {
            approve = false;
        }
        else
        {
            return;
        }

        var id = data[2..];
        var row = store.Get(id);
        if (row is null)
        {
            await AnswerAsync(callback, "Unknown request.", cancellationToken);
            return;
        }

        // Approving requires the stored call to be intact: re-derive its fingerprint and refuse (and burn the request) if it differs.
        var restored = approve ? registry.RestoreApproved(row.Tool, row.Arguments, row.Fingerprint) : null;
        var intact = !approve || restored is not null;
        var outcome = store.TryDecide(id, callback.UserId, approve && intact, time.GetUtcNow().ToUnixTimeMilliseconds());
        switch (outcome)
        {
            case DecisionOutcome.Applied when !intact:
                await Finish(callback, "⚠️ This request could not be verified. Nothing was done.", "Refused.", cancellationToken);
                return;
            case DecisionOutcome.Applied:
                break;
            case DecisionOutcome.Expired:
                await Finish(callback, TelegramApprovalGate.ExpiredText, "Expired.", cancellationToken);
                return;
            default:
                await AnswerAsync(callback, "Already handled.", cancellationToken);
                return;
        }

        await AnswerAsync(callback, approve ? "Approved." : "Denied.", cancellationToken);

        // The same message always carries the outcome, so the buttons disappear and no technical text is sent. This edit comes first
        // so a later result edit can never be overwritten by it.
        await EditAsync(callback, approve ? "✅ Approved." : TelegramApprovalGate.DeniedText, cancellationToken);
        if (gate.TryResolve(id, approve) || !approve)
        {
            // For a live Brain turn the Brain continues and runs the call through the protected path. The result reaches this
            // message through OnExecutedAsync, and the Brain adds its own natural reply.
            return;
        }

        // The process restarted since the request was made: no Brain turn is waiting. The stored call, already verified above, runs
        // through the same registry tool and protected path, and the outcome replaces the text of this same message.
        var tool = restored!.Tool;
        ToolResult result;
        try
        {
            result = tool.Precheck is not null && await tool.Precheck(restored.Arguments, cancellationToken) is { } refused
                ? refused
                : await tool.Execute(restored.Arguments, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            result = ToolResult.Error("The tool failed.");
        }

        await EditAsync(callback, OutcomeText(row.Tool, row.Arguments, result), cancellationToken);
    }

    /// <summary>Called after the protected executor finished an approved call from a live Brain turn: the approval message shows the outcome.</summary>
    public async Task OnExecutedAsync(string toolName, ToolArguments arguments, ToolResult result)
    {
        if (arguments.ApprovalId is { } approvalId && gate.TryTakeMessage(approvalId, out var messageId))
        {
            try
            {
                await api.EditTextAsync(ownerUserId, messageId, OutcomeText(toolName, arguments.Canonical, result), CancellationToken.None);
            }
            catch (Exception)
            {
                // Cosmetic only; the Brain still reports the result.
            }
        }
    }

    /// <summary>Plain-language outcome for the owner. Raw tool output, ids and internal statuses never reach Telegram.</summary>
    public static string OutcomeText(string toolName, string canonicalArguments, ToolResult result)
    {
        if (result.Success)
        {
            var name = NameOf(canonicalArguments);
            return toolName switch
            {
                Windows.WindowsTools.OpenApplication => $"✅ Approved — {name} opened.",
                Windows.WindowsTools.TerminateProcess => $"✅ Approved — {name} force-closed.",
                Windows.WindowsTools.CloseApplication => $"✅ Approved — {name} closed.",
                Windows.WindowsTools.SetUiText => "✅ Approved — typed.",
                Windows.WindowsTools.InvokeUiElement => "✅ Approved — done.",
                Computer.ComputerToolNames.Delete => "✅ Approved — done. It is in the Recycle Bin (or deleted, if you asked for permanent).",
                Computer.ComputerToolNames.EmptyRecycleBin => "✅ Approved — the Recycle Bin is empty.",
                Computer.ComputerToolNames.RestoreRecycled => "✅ Approved — restored.",
                Computer.ComputerToolNames.WriteText => "✅ Approved — the file was updated.",
                Computer.ComputerToolNames.Copy or Computer.ComputerToolNames.Move => "✅ Approved — done.",
                Computer.ComputerToolNames.ArchiveExtract => "✅ Approved — extracted.",
                Windows.WindowsTools.ScrollUi => "✅ Approved — scrolled.",
                Windows.WindowsTools.SetUiRange => "✅ Approved — adjusted.",
                _ => "✅ Approved — done.",
            };
        }

        if (result.Content.Contains("did not close", StringComparison.Ordinal))
        {
            var message = ErrorMessage(result.Content);
            var cut = message.IndexOf(" Nothing was forced", StringComparison.Ordinal);
            var head = cut > 0 ? message[..cut] : "the application did not close.";
            return $"⚠️ Approved, but {head} Nothing was forced.";
        }

        return result.Content.Contains("UNKNOWN", StringComparison.Ordinal)
            ? "⚠️ The result is uncertain. JARVIS will not repeat the action automatically."
            : "⚠️ Approved, but the action could not be completed.";
    }

    private static string ErrorMessage(string content)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(content);
            return document.RootElement.TryGetProperty("error", out var error) && error.GetString() is { } text ? text : string.Empty;
        }
        catch (System.Text.Json.JsonException)
        {
            return string.Empty;
        }
    }

    private static string NameOf(string canonicalArguments)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(canonicalArguments);
            foreach (var property in new[] { "name", "target" })
            {
                if (document.RootElement.TryGetProperty(property, out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String
                    && name.GetString() is { Length: > 0 } text)
                {
                    return text.StartsWith("win-", StringComparison.Ordinal) ? "The window" : char.ToUpperInvariant(text[0]) + text[1..];
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return "The action";
    }

    private async Task Finish(TelegramCallback callback, string text, string toast, CancellationToken cancellationToken)
    {
        await AnswerAsync(callback, toast, cancellationToken);
        await EditAsync(callback, text, cancellationToken);
    }

    private async Task AnswerAsync(TelegramCallback callback, string text, CancellationToken cancellationToken)
    {
        try
        {
            await api.AnswerCallbackAsync(callback.Id, text, cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // Only the button spinner; the decision is already recorded.
        }
    }

    private async Task EditAsync(TelegramCallback callback, string text, CancellationToken cancellationToken)
    {
        if (callback.MessageId == 0)
        {
            return;
        }

        try
        {
            await api.EditTextAsync(callback.ChatId, callback.MessageId, text, cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // Cosmetic only.
        }
    }

    /// <summary>Splits on line breaks where possible so nothing is ever cut off; every part is sent.</summary>
    public static IReadOnlyList<string> Split(string text)
    {
        var parts = new List<string>();
        var rest = text;
        while (rest.Length > MaxMessageLength)
        {
            var cut = rest.LastIndexOf('\n', MaxMessageLength - 1, MaxMessageLength);
            if (cut <= 0)
            {
                cut = MaxMessageLength;
                if (char.IsHighSurrogate(rest[cut - 1]))
                {
                    cut--;
                }
            }

            parts.Add(rest[..cut]);
            rest = rest[cut..].TrimStart('\n');
        }

        parts.Add(rest);
        return parts;
    }

    private async Task SendAsync(string text, CancellationToken cancellationToken)
    {
        foreach (var part in Split(text))
        {
            await api.SendTextAsync(ownerUserId, part, null, cancellationToken);
        }
    }

    private StopTyping KeepTyping(CancellationToken cancellationToken)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    await api.SendTypingAsync(ownerUserId, stop.Token);
                    await Task.Delay(TimeSpan.FromSeconds(4), stop.Token);
                }
            }
            catch (Exception)
            {
                // Best effort only.
            }
        });
        return new StopTyping(stop);
    }

    private sealed class StopTyping(CancellationTokenSource source) : IDisposable
    {
        public void Dispose() => source.Cancel();
    }
}
