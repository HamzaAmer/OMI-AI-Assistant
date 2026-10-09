namespace Jarvis.Core.Lifecycle;

/// <summary>
/// An opaque, ordered point in time supplied by the application layer.
/// Core never reads a clock; it defines no unit, epoch, precision or time zone.
/// </summary>
public readonly record struct Timestamp(long Value) : IComparable<Timestamp>
{
    public int CompareTo(Timestamp other) => Value.CompareTo(other.Value);
}