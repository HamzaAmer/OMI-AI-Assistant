using System.Collections.Concurrent;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// Keyed async locks: callers using the same key take turns, callers using different keys never wait for each other. It is how
/// concurrent commands stay safe: two changes to the same application (for example maximize and minimize Spotify) are applied one
/// after the other, while a change to Spotify and a change to Discord run side by side. There is deliberately no global lock.
/// </summary>
public sealed class ResourceLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var semaphore = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new Releaser(semaphore);
    }

    /// <summary>If someone holds this key right now, waits (up to <paramref name="limit"/>) until they are done. Takes no lock itself.</summary>
    public async Task WaitIfBusyAsync(string key, TimeSpan limit, CancellationToken cancellationToken)
    {
        if (!_locks.TryGetValue(key, out var semaphore) || semaphore.CurrentCount > 0)
        {
            return;
        }

        if (await semaphore.WaitAsync(limit, cancellationToken))
        {
            semaphore.Release();
        }
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
