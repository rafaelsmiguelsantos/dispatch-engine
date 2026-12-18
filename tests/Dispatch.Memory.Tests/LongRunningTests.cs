using System.Buffers;
using Dispatch.Adapters.InMemory;
using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Domain;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Dispatch.Memory.Tests;

/// <summary>Memory tests no. 3 (endurance), 4 (index shrinks back) and 6 (bounded queue).</summary>
public sealed class LongRunningTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 20, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Memory_stays_flat_over_tens_of_thousands_of_rounds()
    {
        const int WarmUpRounds = 5_000;
        const int MeasuredRounds = 40_000;
        const long MarginBytes = 64 * 1024; // under 2 bytes per round

        var positions = new H3PositionStore(_clock, new PositionStoreOptions { Capacity = 500 });
        var orders = new PendingOrders(capacity: 100);
        var round = new DispatchRound(
            new StraightLineTravelTimeProvider(), _clock, ArrayPool<int>.Shared, ArrayPool<long>.Shared);
        var scheduler = new RoundScheduler(orders, positions, round, new IgnoringListener(), _clock, new RoundOptions());
        var random = new Random(42);
        GeoPoint[] stores = [.. Enumerable.Range(0, 50).Select(_ => RandomPoint(random))];
        long nextId = 0;

        int decided = await RunAsync(WarmUpRounds);
        long before = GC.GetTotalMemory(forceFullCollection: true);
        decided += await RunAsync(MeasuredRounds);
        long growth = GC.GetTotalMemory(forceFullCollection: true) - before;

        // New couriers every round prove that people come and go, not just that nothing happens.
        Assert.True(decided > WarmUpRounds, $"only {decided} orders decided");
        Assert.True(growth < MarginBytes, $"grew {growth:N0} bytes");
        GC.KeepAlive(scheduler);

        async Task<int> RunAsync(int rounds)
        {
            int total = 0;
            for (int i = 0; i < rounds; i++)
            {
                for (int n = 0; n < 3; n++)
                {
                    nextId++;
                    positions.Apply(new PositionUpdate(new CourierId(nextId), nextId, 1, RandomPoint(random), _clock.GetUtcNow()));
                    orders.TryAdd(new Order(new OrderId(nextId), stores[random.Next(stores.Length)], _clock.GetUtcNow()));
                }

                total += await scheduler.RunRoundAsync(TestContext.Current.CancellationToken);
                _clock.Advance(TimeSpan.FromSeconds(1));
            }

            return total;
        }
    }

    [Fact]
    public void Index_returns_to_its_initial_size_after_positions_expire()
    {
        var store = new H3PositionStore(_clock, new PositionStoreOptions { Capacity = 1000 });
        var random = new Random(42);
        for (int cycle = 0; cycle < 3; cycle++)
        {
            for (long id = 0; id < 1000; id++)
            {
                store.Apply(new PositionUpdate(new CourierId(id), cycle, 1, RandomPoint(random), _clock.GetUtcNow()));
            }

            Assert.Equal(1000, store.Count);
            Assert.True(store.OccupiedCells > 10);

            _clock.Advance(TimeSpan.FromSeconds(31));
            Assert.Equal(1000, store.RemoveExpired());
            Assert.Equal((0, 0), (store.Count, store.OccupiedCells));
        }
    }

    [Fact]
    public async Task Queue_never_exceeds_its_capacity_under_overload()
    {
        const int Capacity = 100;
        const int Producers = 8;
        const int UpdatesPerProducer = 5_000;
        CancellationToken testToken = TestContext.Current.CancellationToken;

        var gate = new ObservingStore();
        var ingestion = new PositionIngestion(gate, Capacity);
        gate.OnApply = () => gate.HighestPending = Math.Max(gate.HighestPending, ingestion.Pending);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(testToken);

        Task[] producers = [.. Enumerable.Range(0, Producers).Select(producer => Task.Run(
            async () =>
            {
                for (int i = 0; i < UpdatesPerProducer; i++)
                {
                    await ingestion.EnqueueAsync(new PositionUpdate(new CourierId(producer), 1, i, default, default), testToken);
                }
            },
            testToken))];

        // Nobody is consuming yet: the queue fills up and stops exactly at the limit.
        while (ingestion.Pending < Capacity)
        {
            await Task.Delay(1, testToken);
        }

        await Task.Delay(50, testToken);
        Assert.Equal(Capacity, ingestion.Pending);
        Assert.DoesNotContain(producers, producer => producer.IsCompleted);

        Task consumer = ingestion.RunAsync(stop.Token);
        await Task.WhenAll(producers);
        while (gate.Applied < Producers * UpdatesPerProducer)
        {
            await Task.Delay(1, testToken);
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consumer);
        Assert.InRange(gate.HighestPending, 1, Capacity);
    }

    private static GeoPoint RandomPoint(Random random) =>
        new(-23.55 + ((random.NextDouble() - 0.5) * 0.1), -46.63 + ((random.NextDouble() - 0.5) * 0.1));

    private sealed class IgnoringListener : IRoundListener
    {
        public ValueTask RoundDecidedAsync(
            ReadOnlyMemory<RoundDecision> decisions, AssignmentSummary summary, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public void RoundFailed(Exception exception) => throw new InvalidOperationException("Unexpected failure.", exception);
    }

    /// <summary>Observes the queue from the consumer side, at every single update.</summary>
    private sealed class ObservingStore : IPositionStore
    {
        private int _applied;

        public Action OnApply { get; set; } = () => { };

        public int HighestPending { get; set; }

        public int Applied => Volatile.Read(ref _applied);

        public int Count => 0;

        public PositionResult Apply(in PositionUpdate update)
        {
            OnApply();
            Interlocked.Increment(ref _applied);
            return PositionResult.Accepted;
        }

        public int RemoveExpired() => 0;

        public int CopyCandidates(ReadOnlySpan<GeoPoint> stores, Span<CourierId> couriers, Span<GeoPoint> positions) => 0;

        public void SetReserved(CourierId courier, bool reserved)
        {
        }
    }
}
