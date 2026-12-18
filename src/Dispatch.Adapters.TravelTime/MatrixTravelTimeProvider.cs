using System.Collections.Frozen;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Adapters.TravelTime;

/// <summary>Answers from travel times given up front. A pair that was not given is infeasible.</summary>
public sealed class MatrixTravelTimeProvider(
    IEnumerable<KeyValuePair<(GeoPoint Courier, GeoPoint Store), TimeSpan>> travelTimes) : ITravelTimeProvider
{
    private readonly FrozenDictionary<(GeoPoint Courier, GeoPoint Store), int> _seconds =
        travelTimes.ToFrozenDictionary(pair => pair.Key, pair => TravelSeconds.From(pair.Value.TotalSeconds));

    public ValueTask FillTravelSecondsAsync(
        ReadOnlyMemory<GeoPoint> couriers,
        ReadOnlyMemory<GeoPoint> stores,
        Memory<int> travelSeconds,
        CancellationToken cancellationToken)
    {
        Span<int> cells = travelSeconds.Span;
        int cell = 0;
        foreach (GeoPoint store in stores.Span)
        {
            foreach (GeoPoint courier in couriers.Span)
            {
                cells[cell++] = _seconds.GetValueOrDefault((courier, store), CostMatrix.Infeasible);
            }
        }

        return ValueTask.CompletedTask;
    }
}
