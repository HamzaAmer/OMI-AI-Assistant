using Omi.Application.Ports;
using Omi.Core;

namespace Omi.Infrastructure.Platform;

/// <summary>
/// The real UTC clock. Core treats timestamps as opaque ordered values; this adapter chooses milliseconds since the Unix epoch.
/// </summary>
public sealed class SystemClock : IClock
{
    public Timestamp Now() => new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
}
