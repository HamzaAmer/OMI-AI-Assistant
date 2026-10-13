using System.Security.Cryptography;
using System.Text;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// Makes sure only one JARVIS runtime works on one data directory (one profile) at a time: two hosts would both poll Telegram and
/// both run the same approvals. It is a named operating-system mutex derived from the data directory, so it vanishes with the process.
/// </summary>
public sealed class RuntimeInstanceLock : IDisposable
{
    private readonly Mutex _mutex;

    private RuntimeInstanceLock(Mutex mutex)
    {
        _mutex = mutex;
    }

    /// <summary>The lock for this data directory, or null if another JARVIS runtime already holds it.</summary>
    public static RuntimeInstanceLock? TryAcquire(string dataDirectory)
    {
        var normalized = Path.GetFullPath(dataDirectory).TrimEnd('\\').ToUpperInvariant();
        var name = "Local\\JARVIS-runtime-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..24];
        var mutex = new Mutex(initiallyOwned: true, name, out var created);
        if (created)
        {
            return new RuntimeInstanceLock(mutex);
        }

        mutex.Dispose();
        return null;
    }

    public void Dispose()
    {
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Released from another thread at process exit: the operating system frees it anyway.
        }

        _mutex.Dispose();
    }
}
