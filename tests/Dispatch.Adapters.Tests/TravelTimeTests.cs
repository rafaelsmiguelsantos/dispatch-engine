using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Domain;
using Xunit;

namespace Dispatch.Adapters.Tests;

public sealed class TravelTimeTests
{
    private static readonly GeoPoint Se = new(-23.5503, -46.6339);
    private static readonly GeoPoint Paulista = new(-23.5614, -46.6559);

    [Fact]
    public async Task Straight_line_matches_the_known_distance()
    {
        // 2.558 km apart by Haversine; at 36 km/h (10 m/s) without detour, about 256 s.
        int[] seconds = await FillAsync(new StraightLineTravelTimeProvider(speedKmh: 36, detourFactor: 1), [Se, Paulista], [Paulista]);

        Assert.InRange(seconds[0], 254, 258);
        Assert.Equal(0, seconds[1]);
    }

    [Fact]
    public async Task Detour_factor_stretches_the_trip()
    {
        int direct = (await FillAsync(new StraightLineTravelTimeProvider(36, 1), [Se], [Paulista]))[0];
        int detour = (await FillAsync(new StraightLineTravelTimeProvider(36, 2), [Se], [Paulista]))[0];

        Assert.InRange(detour, (2 * direct) - 2, 2 * direct);
    }

    [Fact]
    public async Task Antipodal_points_do_not_break_the_formula()
    {
        int[] seconds = await FillAsync(new StraightLineTravelTimeProvider(), [new GeoPoint(0, 0)], [new GeoPoint(0, 180)]);

        Assert.InRange(seconds[0], 1, CostMatrix.Infeasible - 1);
    }

    [Fact]
    public async Task Matrix_uses_one_row_per_store_and_marks_unknown_pairs()
    {
        GeoPoint ana = new(1, 1), bruno = new(2, 2), pizza = new(3, 3), burger = new(4, 4);
        var provider = new MatrixTravelTimeProvider(new Dictionary<(GeoPoint, GeoPoint), TimeSpan>
        {
            [(ana, pizza)] = TimeSpan.FromMinutes(2),
            [(bruno, pizza)] = TimeSpan.FromMinutes(4),
            [(ana, burger)] = TimeSpan.FromMinutes(3),
        });

        int[] seconds = await FillAsync(provider, [ana, bruno], [pizza, burger]);

        Assert.Equal([120, 240, 180, CostMatrix.Infeasible], seconds);
    }

    private static async Task<int[]> FillAsync(ITravelTimeProvider provider, GeoPoint[] couriers, GeoPoint[] stores)
    {
        int[] seconds = new int[couriers.Length * stores.Length];
        Array.Fill(seconds, -1);
        await provider.FillTravelSecondsAsync(couriers, stores, seconds, TestContext.Current.CancellationToken);
        return seconds;
    }
}
