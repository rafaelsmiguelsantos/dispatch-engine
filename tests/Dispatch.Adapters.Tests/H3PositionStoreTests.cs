using Dispatch.Adapters.InMemory;
using Dispatch.Application;
using Dispatch.Domain;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Dispatch.Adapters.Tests;

public sealed class H3PositionStoreTests
{
    private const double KmPerDegree = 111.195;
    private static readonly GeoPoint Center = new(-23.5503, -46.6339);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 20, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Finds_everyone_close_and_nobody_far()
    {
        H3PositionStore store = CreateStore();
        var random = new Random(42);
        var kmById = new Dictionary<long, double>();
        for (long id = 1; id <= 2000; id++)
        {
            double east = (random.NextDouble() * 16) - 8;
            double north = (random.NextDouble() * 16) - 8;
            kmById[id] = Math.Sqrt((east * east) + (north * north));
            Assert.Equal(PositionResult.Accepted, store.Apply(Update(id, sequence: 1, Offset(east, north))));
        }

        long[] found = Candidates(store, Center);

        Assert.Equal(found.Length, found.Distinct().Count());
        Assert.Subset(found.ToHashSet(), kmById.Where(pair => pair.Value < 1.5).Select(pair => pair.Key).ToHashSet());
        Assert.All(found, id => Assert.InRange(kmById[id], 0, 5));
    }

    [Fact]
    public void Random_operations_keep_the_index_equal_to_a_simple_model()
    {
        H3PositionStore store = CreateStore(capacity: 60);
        var model = new Dictionary<long, (GeoPoint Position, DateTimeOffset MeasuredAt)>();
        var random = new Random(7);

        for (int step = 1; step <= 5000; step++)
        {
            long id = random.Next(80);
            GeoPoint position = random.Next(2) == 0 ? Center : Offset(100, 0); // in range or far away
            PositionResult result = store.Apply(Update(id, step, position));
            if (result == PositionResult.Accepted)
            {
                model[id] = (position, _clock.GetUtcNow());
            }
            else
            {
                Assert.Equal(PositionResult.Full, result);
                Assert.Equal(60, model.Count);
            }

            if (step % 10 == 0)
            {
                _clock.Advance(TimeSpan.FromSeconds(random.Next(8)));
                store.RemoveExpired();
                foreach (long expired in model.Where(p => p.Value.MeasuredAt < _clock.GetUtcNow().AddSeconds(-30)).Select(p => p.Key).ToArray())
                {
                    model.Remove(expired);
                }

                Assert.Equal(model.Count, store.Count);
                Assert.Equal(
                    model.Where(pair => pair.Value.Position == Center).Select(pair => pair.Key).Order(),
                    Candidates(store, Center).Order());
            }
        }
    }

    [Fact]
    public void Bad_readings_are_rejected()
    {
        H3PositionStore store = CreateStore(capacity: 1);
        DateTimeOffset now = _clock.GetUtcNow();

        Assert.Equal(PositionResult.Invalid, store.Apply(Update(1, 5, new GeoPoint(double.NaN, 0))));
        Assert.Equal(PositionResult.OutsideValidity, store.Apply(Update(1, 5, Center) with { MeasuredAt = now.AddSeconds(-31) }));
        Assert.Equal(PositionResult.OutsideValidity, store.Apply(Update(1, 5, Center) with { MeasuredAt = now.AddSeconds(6) }));
        Assert.Equal(PositionResult.Accepted, store.Apply(Update(1, 5, Center)));
        Assert.Equal(PositionResult.Stale, store.Apply(Update(1, 5, Center)));
        Assert.Equal(PositionResult.Full, store.Apply(Update(2, 5, Center)));
    }

    [Fact]
    public void Nearest_rings_come_first_when_the_destination_is_small()
    {
        H3PositionStore store = CreateStore();
        store.Apply(Update(1, 1, Offset(2, 0)));
        store.Apply(Update(2, 1, Center));
        store.Apply(Update(3, 1, Offset(0, 2)));

        var couriers = new CourierId[1];
        Assert.Equal(1, store.CopyCandidates([Center], couriers, new GeoPoint[1]));
        Assert.Equal(new CourierId(2), couriers[0]);
    }

    [Fact]
    public void A_crowded_store_does_not_take_every_candidate_from_the_others()
    {
        H3PositionStore store = CreateStore();
        GeoPoint quietStore = Offset(50, 0);
        for (long id = 1; id <= 20; id++)
        {
            store.Apply(Update(id, 1, Center));
        }

        store.Apply(Update(99, 1, quietStore));

        var couriers = new CourierId[10];
        Assert.Equal(10, store.CopyCandidates([Center, quietStore], couriers, new GeoPoint[10]));
        Assert.Contains(new CourierId(99), couriers);
    }

    [Fact]
    public void Reserved_couriers_are_hidden_even_after_moving()
    {
        H3PositionStore store = CreateStore();
        store.Apply(Update(1, 1, Center));
        store.Reserve(new CourierId(1), _clock.GetUtcNow().AddMinutes(1));
        store.Apply(Update(1, 2, Offset(1, 0)));
        Assert.Empty(Candidates(store, Center));

        store.Release(new CourierId(1));
        Assert.Equal([1], Candidates(store, Center));
    }

    [Fact]
    public void Reservation_outlives_a_lost_signal_and_ends_on_time()
    {
        H3PositionStore store = CreateStore();
        store.Apply(Update(1, 1, Center));
        store.Reserve(new CourierId(1), _clock.GetUtcNow().AddSeconds(60));

        _clock.Advance(TimeSpan.FromSeconds(40));
        Assert.Equal(1, store.RemoveExpired());
        store.Apply(Update(1, 2, Center));
        Assert.Empty(Candidates(store, Center));

        _clock.Advance(TimeSpan.FromSeconds(20));
        store.RemoveExpired();
        Assert.Equal([1], Candidates(store, Center));
    }

    private H3PositionStore CreateStore(int capacity = 5000) => new(_clock, new PositionStoreOptions { Capacity = capacity });

    private PositionUpdate Update(long courier, long sequence, GeoPoint position) =>
        new(new CourierId(courier), Session: 1, sequence, position, _clock.GetUtcNow());

    private static GeoPoint Offset(double eastKm, double northKm) => new(
        Center.Latitude + (northKm / KmPerDegree),
        Center.Longitude + (eastKm / (KmPerDegree * Math.Cos(Center.Latitude * Math.PI / 180))));

    private static long[] Candidates(H3PositionStore store, params GeoPoint[] stores)
    {
        var couriers = new CourierId[5000];
        int count = store.CopyCandidates(stores, couriers, new GeoPoint[5000]);
        return [.. couriers.Take(count).Select(courier => courier.Value)];
    }
}
