using System.Collections.Concurrent;

namespace Jarvis.Intelligence;

/// <summary>One typed collection of agent records. Updates are optimistic: a stale writer is refused.</summary>
public interface IAgentCollection<T> where T : class, IAgentEntity
{
    T? Get(string id);

    T? ByRef(int reference);

    /// <summary>At most <paramref name="limit"/> records, oldest reference first.</summary>
    IReadOnlyList<T> All(int limit = 500);

    int NextRef();

    bool Insert(T entity);

    /// <summary>Writes the entity if (and only if) the stored version is <paramref name="expectedVersion"/>.</summary>
    bool Update(T entity, int expectedVersion);

    bool Delete(string id);
}

/// <summary>Durable storage of the personal agent's records and its small key/value context.</summary>
public interface IAgentStore
{
    IAgentCollection<Project> Projects { get; }

    IAgentCollection<Goal> Goals { get; }

    IAgentCollection<OpenLoop> Loops { get; }

    IAgentCollection<Routine> Routines { get; }

    IAgentCollection<Milestone> Milestones { get; }

    IAgentCollection<SuggestionRecord> Suggestions { get; }

    string? GetValue(string key);

    void SetValue(string key, string value);

    void DeleteValue(string key);
}

/// <summary>The in-memory store (tests, and the fallback when no database is available). Same semantics as the durable one.</summary>
public sealed class InMemoryAgentStore : IAgentStore
{
    private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

    public IAgentCollection<Project> Projects { get; } = new MemoryCollection<Project>();

    public IAgentCollection<Goal> Goals { get; } = new MemoryCollection<Goal>();

    public IAgentCollection<OpenLoop> Loops { get; } = new MemoryCollection<OpenLoop>();

    public IAgentCollection<Routine> Routines { get; } = new MemoryCollection<Routine>();

    public IAgentCollection<Milestone> Milestones { get; } = new MemoryCollection<Milestone>();

    public IAgentCollection<SuggestionRecord> Suggestions { get; } = new MemoryCollection<SuggestionRecord>();

    public string? GetValue(string key) => _values.TryGetValue(key, out var value) ? value : null;

    public void SetValue(string key, string value) => _values[key] = value;

    public void DeleteValue(string key) => _values.TryRemove(key, out _);

    private sealed class MemoryCollection<T> : IAgentCollection<T> where T : class, IAgentEntity
    {
        private readonly object _gate = new();
        private readonly List<T> _items = [];

        public T? Get(string id)
        {
            lock (_gate)
            {
                return _items.FirstOrDefault(i => i.Id == id);
            }
        }

        public T? ByRef(int reference)
        {
            lock (_gate)
            {
                return _items.FirstOrDefault(i => i.Ref == reference);
            }
        }

        public IReadOnlyList<T> All(int limit = 500)
        {
            lock (_gate)
            {
                return [.. _items.OrderBy(i => i.Ref).Take(limit)];
            }
        }

        public int NextRef()
        {
            lock (_gate)
            {
                return _items.Count == 0 ? 1 : _items.Max(i => i.Ref) + 1;
            }
        }

        public bool Insert(T entity)
        {
            lock (_gate)
            {
                if (_items.Any(i => i.Id == entity.Id || (entity.Ref > 0 && i.Ref == entity.Ref)))
                {
                    return false;
                }

                _items.Add(entity);
                return true;
            }
        }

        public bool Update(T entity, int expectedVersion)
        {
            lock (_gate)
            {
                var index = _items.FindIndex(i => i.Id == entity.Id);
                if (index < 0 || _items[index].Version != expectedVersion)
                {
                    return false;
                }

                _items[index] = entity;
                return true;
            }
        }

        public bool Delete(string id)
        {
            lock (_gate)
            {
                return _items.RemoveAll(i => i.Id == id) > 0;
            }
        }
    }
}