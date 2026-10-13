namespace Jarvis.Infrastructure.Computer;

/// <summary>
/// Locks over filesystem resources where overlapping paths conflict: while something works on a folder nothing else works on that
/// folder or anything inside it, and a rename of a file waits for a copy that reads it. Independent paths never wait for each other.
/// Keys are the ones in <see cref="ComputerAction.ResourceKeys"/> ("fs:C:\...", "archive:...", "screen:capture"). Waiting is fair:
/// requests are granted in arrival order, and a request is granted only when no earlier waiting request overlaps it either.
/// </summary>
public sealed class PathLocks
{
    private readonly object _gate = new();
    private readonly List<Lease> _held = [];
    private readonly List<Waiter> _waiting = [];

    public int HeldCount
    {
        get
        {
            lock (_gate)
            {
                return _held.Count;
            }
        }
    }

    public async Task<IDisposable> AcquireAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        Waiter? waiter = null;
        Lease? immediate = null;
        lock (_gate)
        {
            if (!Conflicts(keys, _waiting.Count))
            {
                immediate = new Lease(this, keys);
                _held.Add(immediate);
            }
            else
            {
                waiter = new Waiter(keys);
                _waiting.Add(waiter);
            }
        }

        if (immediate is not null)
        {
            return immediate;
        }

        using var registration = cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (_waiting.Remove(waiter!))
                {
                    waiter!.Completion.TrySetCanceled(cancellationToken);
                }
            }
        });
        return await waiter!.Completion.Task;
    }

    private bool Conflicts(IReadOnlyList<string> keys, int waitingToCheck)
    {
        if (_held.Any(l => Overlap(l.Keys, keys)))
        {
            return true;
        }

        return _waiting.Take(waitingToCheck).Any(w => Overlap(w.Keys, keys));
    }

    private static bool Overlap(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        foreach (var x in a)
        {
            foreach (var y in b)
            {
                if (KeysOverlap(x, y))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool KeysOverlap(string x, string y)
    {
        // "fs:C:\A" and "fs:C:\A\B" overlap; "archive:" and "screen:" keys only match themselves.
        if (x.StartsWith("fs:", StringComparison.Ordinal) && y.StartsWith("fs:", StringComparison.Ordinal))
        {
            return PathPolicy.Overlaps(x[3..], y[3..]);
        }

        return string.Equals(x, y, StringComparison.Ordinal);
    }

    private void Release(Lease lease)
    {
        lock (_gate)
        {
            _held.Remove(lease);
            for (var i = 0; i < _waiting.Count;)
            {
                var candidate = _waiting[i];
                if (!_held.Any(l => Overlap(l.Keys, candidate.Keys)) && !_waiting.Take(i).Any(w => Overlap(w.Keys, candidate.Keys)))
                {
                    _waiting.RemoveAt(i);
                    var granted = new Lease(this, candidate.Keys);
                    _held.Add(granted);
                    if (!candidate.Completion.TrySetResult(granted))
                    {
                        _held.Remove(granted);
                    }

                    continue;
                }

                i++;
            }
        }
    }

    private sealed class Waiter(IReadOnlyList<string> keys)
    {
        public IReadOnlyList<string> Keys { get; } = keys;

        public TaskCompletionSource<IDisposable> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lease(PathLocks owner, IReadOnlyList<string> keys) : IDisposable
    {
        private int _released;

        public IReadOnlyList<string> Keys { get; } = keys;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(this);
            }
        }
    }
}
