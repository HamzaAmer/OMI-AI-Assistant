using System.Collections.Concurrent;
using Jarvis.Brain;

namespace Jarvis.Infrastructure.Telegram;

/// <summary>
/// The owner's Telegram chat as a transport for the one JARVIS Brain. Only the numeric Telegram user id of the owner (in a private
/// chat) is ever served; every other update is silently ignored: no reply, no Brain turn, no tool, no machine information.
/// Text goes to the same <see cref="BrainService"/>; Approve/Deny callbacks are recorded once in the durable store and either
/// release the waiting Brain turn or, if the process restarted meanwhile, run the stored approved call through the same registry tool
/// (and so the same protected Application path). This class never touches Windows itself.
/// Brain turns are serialized: one conversation, one turn at a time.
/// </summary>
public sealed class TelegramTransport(
    ITelegramApi api,
    long ownerUserId,
    BrainService brain,
    TelegramApprovalGate gate,
    PendingApprovalStore store,
    ToolRegistry registry,
    TimeProvider time,
    TextWriter log)
{
    public const int MaxMessageLength = 3800;

    public const string HelpText =
        "JARVIS is here. Write to me in Arabic or English: ask about this computer, or ask me to open or close an application. " +
        "Anything that changes the computer needs your Approve tap first.\n/help shows this message.";

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

    /// <summary>Long-polls Telegram until cancelled. Transient errors are logged by type only and retried with a growing pause.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        long offset = 0;
        var pause = TimeSpan.FromSeconds(1);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var updates = await api.GetUpdatesAsync(offset, 30, cancellationToken);
                pause = TimeSpan.FromSeconds(1);
                foreach (var update in updates)
                {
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

        try
        {
            await Task.WhenAll(_inFlight.Keys);
        }
        catch (Exception)
        {
            // Handlers log their own failures.
        }
    }

    /// <summary>Handles one update in the background so a Brain turn waiting for approval never blocks the callback that resolves it.</summary>
    private void Dispatch(TelegramUpdate update, CancellationToken cancellationToken)
    {
        var task = Task.Run(async () =>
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
        });
        _inFlight[task] = 0;
        _ = task.ContinueWith(t => _inFlight.TryRemove(t, out _), TaskScheduler.Default);
    }

    public async Task HandleAsync(TelegramUpdate update, CancellationToken cancellationToken)
    {
        if (update.Message is { } message)
        {
            await HandleMessageAsync(message, cancellationToken);
        }
        else if (update.Callback is { } callback)
        {
            await HandleCallbackAsync(callback, cancellationToken);
        }
    }

    private async Task HandleMessageAsync(TelegramMessage message, CancellationToken cancellationToken)
    {
        // Authorization is the numeric sender id in the owner's private chat. Usernames and display names are never looked at.
        if (message.UserId != ownerUserId || !message.IsPrivate || message.ChatId != ownerUserId)
        {
            return;
        }

        // Voice, photos, files, stickers and the like have no text and are ignored.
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

        if (_turn.CurrentCount == 0)
        {
            await api.SendTextAsync(ownerUserId, "I am still busy with your previous request. If it is waiting for your approval, only its Approve/Deny buttons can answer it; typing cannot. Your message is queued.", null, cancellationToken);
        }

        await _turn.WaitAsync(cancellationToken);
        try
        {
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
        finally
        {
            _turn.Release();
        }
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
        if (arguments.ApprovalFingerprint is { } fingerprint && gate.TryTakeMessage(fingerprint, out var messageId))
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
                Windows.WindowsTools.TerminateProcess => $"✅ Approved — {name} closed.",
                _ => "✅ Approved — done.",
            };
        }

        return result.Content.Contains("UNKNOWN", StringComparison.Ordinal)
            ? "⚠️ The result is uncertain. JARVIS will not repeat the action automatically."
            : "⚠️ Approved, but the action could not be completed.";
    }

    private static string NameOf(string canonicalArguments)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(canonicalArguments);
            if (document.RootElement.TryGetProperty("name", out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String
                && name.GetString() is { Length: > 0 } text)
            {
                return char.ToUpperInvariant(text[0]) + text[1..];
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
