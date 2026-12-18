using Dispatch.Domain;

namespace Dispatch.Application;

public enum PositionResult
{
    Accepted,

    /// <summary>A newer reading is already known.</summary>
    Stale,

    /// <summary>Too old to be useful, or dated in the future.</summary>
    OutsideValidity,

    /// <summary>Not a place on Earth.</summary>
    Invalid,

    /// <summary>The store is at capacity and this courier is not in it.</summary>
    Full,
}

/// <summary>Output port: last known courier positions. Implementations are thread-safe and bounded.</summary>
public interface IPositionStore
{
    /// <summary>Number of couriers currently held.</summary>
    int Count { get; }

    PositionResult Apply(in PositionUpdate update);

    /// <summary>Drops couriers whose last reading is past its validity. Returns how many.</summary>
    int RemoveExpired();

    /// <summary>
    /// Copies, as one consistent snapshot, the free couriers around any of the stores, nearest
    /// first. Each courier appears once. When not everyone fits, every store still gets its share.
    /// </summary>
    int CopyCandidates(ReadOnlySpan<GeoPoint> stores, Span<CourierId> couriers, Span<GeoPoint> positions);

    /// <summary>Hides or shows a courier to future rounds. Ignored if the courier is unknown.</summary>
    void SetReserved(CourierId courier, bool reserved);
}
