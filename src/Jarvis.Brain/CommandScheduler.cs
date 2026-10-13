using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Jarvis.Brain;

/// <summary>
/// The identity of the command the current code is working for. It flows with the asynchronous execution of one command, so any layer
/// below the Brain (a tool, the protected path, the desktop) can tell which command it serves without the id being passed around.
/// </summary>
public static class CommandScope
{
    private static readonly AsyncLocal<string?> Id = new();

    /// <summary>The id of the command this code runs for, or null outside any command.</summary>
    public static string? Current => Id.Value;

    /// <summary>Makes <paramref name="commandId"/> the current command until the returned scope is disposed.</summary>
    public static IDisposable Begin(string commandId)
    {
        var previous = Id.Value;
        Id.Value = commandId;
        return new Scope(previous);
    }

    private sealed class Scope(string? previous) : IDisposable
    {
        public void Dispose() => Id.Value = previous;
    }
}

/// <summary>A command that was accepted by the scheduler. Completing never throws: a failure stays inside its own command.</summary>
public sealed class CommandHandle
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal CommandHandle(string id)
    {
        Id = id;
    }

    /// <summary>Internal identity of the command. It is never shown to the owner.</summary>
    public string Id { get; }

    /// <summary>Completes when the command finished, failed or was cancelled.</summary>
    public Task Completion => _done.Task;

    internal CancellationToken Token => _cancel.Token;

    /// <summary>Asks the command to stop. Anything it already did in the real world is not undone.</summary>
    public void Cancel() => _cancel.Cancel();

    internal void Finish() => _done.TrySetResult();

    internal void Link(CancellationToken external) => external.Register(static state => ((CommandHandle)state!)._cancel.Cancel(), this);
}

/// <summary>
/// Accepts owner commands instantly and runs them with a bounded number of workers. Intake never waits for execution: a command is
/// queued and starts as soon as one of <c>maxActive</c> slots is free. A command that waits for the owner (an approval) gives its slot
/// back while it waits (<see cref="ReleaseWhileWaiting"/>), so approvals never freeze unrelated commands. Each command runs in its own
/// task with its own cancellation, and an exception in one never reaches the scheduler or another command. This is an internal resource
/// limit, not a limit on how many commands the owner may send: any number can be queued.
/// </summary>
public sealed class CommandScheduler
{
    private static readonly AsyncLocal<Lease?> CurrentLease = new();

    private readonly SemaphoreSlim _slots;
    private readonly Channel<(CommandHandle Handle, Func<CancellationToken, Task> Work)> _queue = Channel.CreateUnbounded<(CommandHandle, Func<CancellationToken, Task>)>();
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly Task _pump;
    private int _active;
    private int _maxObserved;
    private int _queued;

    public CommandScheduler(int maxActive = 6)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxActive, 1);
        MaxActive = maxActive;
        _slots = new SemaphoreSlim(maxActive, maxActive);
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>The most commands that may be executing at once.</summary>
    public int MaxActive { get; }

    /// <summary>Commands executing right now (not counting ones waiting for the owner).</summary>
    public int Active => Volatile.Read(ref _active);

    /// <summary>The highest <see cref="Active"/> ever seen.</summary>
    public int MaxObservedActive => Volatile.Read(ref _maxObserved);

    /// <summary>Commands accepted but not started yet.</summary>
    public int Queued => Volatile.Read(ref _queued);

    /// <summary>Accepts a command immediately. It runs when a slot is free.</summary>
    public CommandHandle Submit(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var handle = new CommandHandle(Guid.NewGuid().ToString("N"));
        handle.Link(_stop.Token);
        Interlocked.Increment(ref _queued);
        if (!_queue.Writer.TryWrite((handle, work)))
        {
            Interlocked.Decrement(ref _queued);
            handle.Cancel();
            handle.Finish();
        }

        return handle;
    }

    /// <summary>
    /// Runs a wait that depends on the owner (an approval) without holding an execution slot, and takes a slot again afterwards.
    /// Outside a scheduled command it just runs the wait.
    /// </summary>
    public static async Task<T> ReleaseWhileWaiting<T>(Func<Task<T>> wait)
    {
        var lease = CurrentLease.Value;
        if (lease is null)
        {
            return await wait();
        }

        lease.Suspend();
        try
        {
            return await wait();
        }
        finally
        {
            await lease.ResumeAsync();
        }
    }

    /// <summary>Stops intake, cancels everything still running and waits for it to end. Safe to call more than once.</summary>
    public async Task StopAsync()
    {
        _queue.Writer.TryComplete();
        await _stop.CancelAsync();
        try
        {
            await _pump;
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            // Commands were cancelled; a call that cannot be interrupted must not hold the shutdown forever.
            await Task.WhenAll(_running.Keys.ToArray()).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
        }
    }

    /// <summary>Waits until every command accepted so far has finished. Used by tests and orderly shutdown.</summary>
    public async Task WhenIdleAsync()
    {
        while (Queued > 0 || !_running.IsEmpty)
        {
            await Task.WhenAll(_running.Keys.ToArray());
            await Task.Delay(5);
        }
    }

    private async Task PumpAsync()
    {
        CommandHandle? waiting = null;
        try
        {
            await foreach (var (handle, work) in _queue.Reader.ReadAllAsync(_stop.Token))
            {
                waiting = handle;
                await _slots.WaitAsync(_stop.Token);
                waiting = null;
                Interlocked.Decrement(ref _queued);
                var lease = new Lease(this);
                var task = Task.Run(() => RunAsync(handle, work, lease));
                _running[task] = 0;
                _ = task.ContinueWith(t => _running.TryRemove(t, out _), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown: whatever is still queued is cancelled below.
        }

        if (waiting is not null)
        {
            // It was taken from the queue but never got a slot.
            Interlocked.Decrement(ref _queued);
            waiting.Cancel();
            waiting.Finish();
        }

        while (_queue.Reader.TryRead(out var leftover))
        {
            Interlocked.Decrement(ref _queued);
            leftover.Handle.Cancel();
            leftover.Handle.Finish();
        }
    }

    private async Task RunAsync(CommandHandle handle, Func<CancellationToken, Task> work, Lease lease)
    {
        lease.Entered();
        CurrentLease.Value = lease;
        try
        {
            await work(handle.Token);
        }
        catch (Exception)
        {
            // A failing command is its own problem: the scheduler and every other command carry on.
        }
        finally
        {
            lease.Leave();
            handle.Finish();
        }
    }

    private void Entered()
    {
        var now = Interlocked.Increment(ref _active);
        int seen;
        while (now > (seen = Volatile.Read(ref _maxObserved)) && Interlocked.CompareExchange(ref _maxObserved, now, seen) != seen)
        {
        }
    }

    private sealed class Lease(CommandScheduler owner)
    {
        private readonly object _gate = new();
        private bool _holding;

        public void Entered()
        {
            lock (_gate)
            {
                _holding = true;
            }

            owner.Entered();
        }

        public void Suspend()
        {
            lock (_gate)
            {
                if (!_holding)
                {
                    return;
                }

                _holding = false;
            }

            Interlocked.Decrement(ref owner._active);
            owner._slots.Release();
        }

        public async Task ResumeAsync()
        {
            await owner._slots.WaitAsync();
            lock (_gate)
            {
                _holding = true;
            }

            owner.Entered();
        }

        public void Leave()
        {
            lock (_gate)
            {
                if (!_holding)
                {
                    return;
                }

                _holding = false;
            }

            Interlocked.Decrement(ref owner._active);
            owner._slots.Release();
        }
    }
}

/// <summary>An approval gate that gives its command's execution slot back while the owner decides.</summary>
public sealed class SlotReleasingApprovalGate(IApprovalGate inner) : IApprovalGate
{
    public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default) =>
        CommandScheduler.ReleaseWhileWaiting(() => inner.RequestAsync(request, cancellationToken));
}

/// <summary>
/// Bounds how many language-model calls are in flight at once, separately from how many commands run. Commands keep being accepted
/// and OS actions keep running; only the calls to the provider queue here, so a burst of messages cannot exceed the provider's quota
/// all at once. A failed call frees its place immediately, so one rate-limit error never blocks the others.
/// </summary>
public sealed class BoundedLlmClient(ILlmClient inner, int maxConcurrent = 2) : ILlmClient
{
    private readonly SemaphoreSlim _gate = new(maxConcurrent, maxConcurrent);

    public int InFlight => maxConcurrent - _gate.CurrentCount;

    public async Task<LlmResponse> CompleteAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await inner.CompleteAsync(messages, tools, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}
