using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Simulator;

internal sealed class ArticleClock : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
}

/// <summary>The article gives travel times directly, so positions are ignored.</summary>
internal sealed class ArticleTravelTimes : ITravelTimeProvider
{
    // Rows: pizza, burger. Columns: Ana, Bruno.
    private static readonly int[] Seconds = [2 * 60, 4 * 60, 3 * 60, 12 * 60];

    public ValueTask FillTravelSecondsAsync(
        ReadOnlyMemory<GeoPoint> couriers,
        ReadOnlyMemory<GeoPoint> stores,
        Memory<int> travelSeconds,
        CancellationToken cancellationToken)
    {
        Seconds.CopyTo(travelSeconds);
        return ValueTask.CompletedTask;
    }
}
