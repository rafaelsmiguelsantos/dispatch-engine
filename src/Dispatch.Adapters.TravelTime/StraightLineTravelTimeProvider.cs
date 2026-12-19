using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Adapters.TravelTime;

/// <summary>
/// Great-circle distance (Haversine) at constant speed. Streets are never straight, so the
/// distance is multiplied by a detour factor. Needs no network and never fails.
/// </summary>
public sealed class StraightLineTravelTimeProvider : ITravelTimeProvider
{
    private const double EarthRadiusMeters = 6_371_000;
    private const double RadiansPerDegree = Math.PI / 180;

    private readonly double _secondsPerMeter;

    public StraightLineTravelTimeProvider(double speedKmh = 25, double detourFactor = 1.3)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(speedKmh);
        ArgumentOutOfRangeException.ThrowIfLessThan(detourFactor, 1);
        _secondsPerMeter = detourFactor * 3.6 / speedKmh;
    }

    public ValueTask FillTravelSecondsAsync(
        ReadOnlyMemory<GeoPoint> couriers,
        ReadOnlyMemory<GeoPoint> stores,
        Memory<int> travelSeconds,
        CancellationToken cancellationToken)
    {
        Fill(couriers.Span, stores.Span, travelSeconds.Span, cancellationToken);
        return ValueTask.CompletedTask;
    }

    internal void Fill(
        ReadOnlySpan<GeoPoint> couriers, ReadOnlySpan<GeoPoint> stores, Span<int> travelSeconds, CancellationToken cancellationToken)
    {
        int cell = 0;
        foreach (GeoPoint store in stores)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (GeoPoint courier in couriers)
            {
                travelSeconds[cell++] = TravelSeconds.From(Meters(courier, store) * _secondsPerMeter);
            }
        }
    }

    private static double Meters(GeoPoint a, GeoPoint b)
    {
        double latitude = Math.Sin((b.Latitude - a.Latitude) * RadiansPerDegree / 2);
        double longitude = Math.Sin((b.Longitude - a.Longitude) * RadiansPerDegree / 2);
        double h = (latitude * latitude)
            + (Math.Cos(a.Latitude * RadiansPerDegree) * Math.Cos(b.Latitude * RadiansPerDegree) * longitude * longitude);

        // Rounding can push h slightly above 1 for antipodal points, and Asin would return NaN.
        return 2 * EarthRadiusMeters * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }
}
