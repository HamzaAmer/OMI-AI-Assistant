using Jarvis.Core;

namespace Jarvis.Application.Ports;

/// <summary>
/// Clock Port. The application layer owns obtaining time; Core never reads a wall clock and receives every time as an
/// explicit <see cref="Timestamp"/> in its context. No time source, unit, epoch or precision is chosen here.
/// </summary>
public interface IClock
{
    /// <summary>The current time as an opaque Core timestamp.</summary>
    Timestamp Now();
}