using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>Output port that answers the engine's only geographic question: "how long from A to B?".</summary>
public interface ITravelTimeProvider
{
    /// <summary>
    /// Writes one row per store and one column per courier, in whole seconds. Unreachable pairs
    /// get <see cref="CostMatrix.Infeasible"/>. Every cell must be written: the buffer is pooled
    /// and arrives dirty. The provider must not touch it after the returned task completes.
    /// </summary>
    ValueTask FillTravelSecondsAsync(
        ReadOnlyMemory<GeoPoint> couriers,
        ReadOnlyMemory<GeoPoint> stores,
        Memory<int> travelSeconds,
        CancellationToken cancellationToken);
}
