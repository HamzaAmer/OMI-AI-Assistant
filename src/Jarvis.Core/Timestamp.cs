namespace Jarvis.Core;

/// <summary>
/// An opaque, ordered point in time supplied by the application layer, shared by the Task lifecycle and the
/// contract envelope. Core never reads a clock; it defines no unit, epoch, precision or time zone.
/// </summary>
public readonly record struct Timestamp(long Value) : IComparable<Timestamp>
{
    public int CompareTo(Timestamp other) => Value.CompareTo(other.Value);
}