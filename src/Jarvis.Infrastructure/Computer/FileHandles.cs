using System.Security.Cryptography;

namespace Jarvis.Infrastructure.Computer;

/// <summary>
/// Opaque, short-lived references to items JARVIS showed the owner ("f-3a9c1e"). A search result or a listing carries one per entry, so
/// "the second one" means exactly that file, whichever other commands are running. A handle is only a reference to a path: it grants
/// nothing, every use is checked by the path policy again, and it expires. It is never a global "last file".
/// </summary>
public sealed class FileHandles(TimeProvider time)
{
    public const int MaxHandles = 4000;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(45);

    private readonly object _gate = new();
    private readonly Dictionary<string, (string Path, DateTimeOffset At)> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _byPath = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsHandle(string? text) =>
        text is { Length: 8 } && text.StartsWith("f-", StringComparison.Ordinal) && text[2..].All(c => char.IsAsciiHexDigitLower(c));

    public string Issue(string path)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (_byPath.TryGetValue(path, out var known) && _byId.TryGetValue(known, out var entry) && now - entry.At < Lifetime)
            {
                _byId[known] = (path, now);
                return known;
            }

            if (_byId.Count >= MaxHandles)
            {
                Prune(now);
            }

            string id;
            do
            {
                id = "f-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
            }
            while (_byId.ContainsKey(id));

            _byId[id] = (path, now);
            _byPath[path] = id;
            return id;
        }
    }

    public bool TryGet(string id, out string path)
    {
        lock (_gate)
        {
            if (_byId.TryGetValue(id, out var entry) && time.GetUtcNow() - entry.At < Lifetime)
            {
                path = entry.Path;
                return true;
            }
        }

        path = string.Empty;
        return false;
    }

    private void Prune(DateTimeOffset now)
    {
        var expired = _byId.Where(p => now - p.Value.At >= Lifetime).Select(p => p.Key).ToList();
        if (expired.Count == 0)
        {
            expired = [.. _byId.OrderBy(p => p.Value.At).Take(MaxHandles / 4).Select(p => p.Key)];
        }

        foreach (var id in expired)
        {
            if (_byId.Remove(id, out var entry) && _byPath.TryGetValue(entry.Path, out var current) && current == id)
            {
                _byPath.Remove(entry.Path);
            }
        }
    }
}
