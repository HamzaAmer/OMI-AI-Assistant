using Omi.Intelligence;
using Omi.Scheduling;

namespace Omi.Runtime;

/// <summary>One way a proactive notice (the morning brief, a heads-up) reaches the owner. The text is shown, never interpreted.</summary>
public interface INoticeChannel
{
    string Name { get; }

    Task<bool> SendAsync(string text, CancellationToken cancellationToken);
}

/// <summary>The local sink: the runtime's own activity. The IPC service attaches itself, so a Desktop that connects later still sees it.</summary>
public sealed class RuntimeNoticeChannel : INoticeChannel
{
    public string Name => "desktop";

    public Action<string>? Sink { get; set; }

    public Task<bool> SendAsync(string text, CancellationToken cancellationToken)
    {
        if (Sink is not { } sink)
        {
            return Task.FromResult(false);
        }

        sink(text);
        return Task.FromResult(true);
    }
}

/// <summary>Sends the notice to the owner's private Telegram chat (only the one authenticated owner id is ever addressed).</summary>
public sealed class TelegramNoticeChannel(Omi.Infrastructure.Telegram.ITelegramApi api, long ownerUserId) : INoticeChannel
{
    public string Name => "telegram";

    public async Task<bool> SendAsync(string text, CancellationToken cancellationToken)
    {
        await api.SendTextAsync(ownerUserId, text, null, cancellationToken);
        return true;
    }
}

/// <summary>
/// The runtime's proactive loop: once a minute it sends the heads-ups that are due and, once a day, the morning brief, within the
/// owner's settings (<see cref="Proactivity"/>). It only tells: it holds no tool, no approval and no handle on the scheduler's work.
/// A notice is marked as said only after at least one channel took it, so a moment with no channel is tried again on the next tick.
/// </summary>
public sealed class ProactiveService : IDisposable
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);

    private readonly Proactivity _proactivity;
    private readonly PersonalAgent? _agent;
    private readonly IReadOnlyList<INoticeChannel> _channels;
    private readonly TimeProvider _time;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private int _started;

    public ProactiveService(Proactivity proactivity, PersonalAgent? agent, IReadOnlyList<INoticeChannel> channels, TimeProvider? time = null, Action<string>? log = null)
    {
        _proactivity = proactivity;
        _agent = agent;
        _channels = channels;
        _time = time ?? TimeProvider.System;
        _log = log ?? (_ => { });
    }

    public Proactivity Proactivity => _proactivity;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
        {
            // Stopping never hangs on a send.
        }
    }

    /// <summary>Sends whatever is due now. Returns how many notices were delivered.</summary>
    public async Task<int> TickAsync(CancellationToken cancellationToken = default)
    {
        await _tickGate.WaitAsync(cancellationToken);
        try
        {
            var now = _time.GetUtcNow();
            var arabic = _proactivity.Settings.Arabic;
            var sent = 0;
            foreach (var item in _proactivity.HeadsUpsDue(now))
            {
                if (await SendAsync(_proactivity.ComposeHeadsUp(item, arabic), cancellationToken))
                {
                    _proactivity.MarkHeadsUp(item.Key);
                    _log($"proactive: heads-up for #{item.Ref}");
                    sent++;
                }
            }

            if (_proactivity.BriefDue(now) is { } day)
            {
                var context = _agent?.DailyContext() is { } reply ? (arabic ? reply.Arabic : reply.English) : null;
                if (_proactivity.ComposeBrief(now, arabic, context) is not { } brief)
                {
                    // Nothing to say today: the day is done, not retried every minute.
                    _proactivity.MarkBrief(day);
                    _log("proactive: morning brief skipped (nothing to say)");
                }
                else if (await SendAsync(brief, cancellationToken))
                {
                    _proactivity.MarkBrief(day);
                    _log("proactive: morning brief sent");
                    sent++;
                }
            }

            return sent;
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private async Task<bool> SendAsync(string text, CancellationToken cancellationToken)
    {
        var delivered = false;
        foreach (var channel in _channels)
        {
            try
            {
                delivered |= await channel.SendAsync(text, cancellationToken);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                _log($"proactive: channel {channel.Name} failed ({failure.GetType().Name})");
            }
        }

        return delivered;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception failure)
            {
                _log("proactive: tick failed " + failure.GetType().Name);
            }

            try
            {
                await Task.Delay(TickInterval, _time, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _tickGate.Dispose();
    }
}
