using Jarvis.Brain;
using Jarvis.Infrastructure.Runtime;
using Jarvis.Memory;

namespace Jarvis.Infrastructure.Memory;

/// <summary>
/// Composes Personal Memory for one runtime: the durable store in the runtime's own database, the shared service, and its typed tools
/// registered on the Brain's registry. Every transport of the same runtime gets this one instance, so there is one memory.
/// </summary>
public static class PersonalMemoryModule
{
    public static PersonalMemory Attach(ToolRegistry registry, BrainService brain, string databasePath, IValueProtector? protector = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(brain);
        var memory = new PersonalMemory(new SqliteMemoryStore(new SqliteDatabase(databasePath), protector));
        var exports = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath)) ?? ".", "exports");
        registry.Register(MemoryTools.Create(memory, exports));
        brain.Memory = memory;
        return memory;
    }
}
