using System.Buffers;
using Dispatch.Adapters.InMemory;
using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Domain;
using Dispatch.Tests.Shared;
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
        var store = new InMemoryOfferStore(new OfferStoreLimits { MaxClosedOffers = 100 });
        var intake = new OrderIntake(orders, store);
        var blocked = new BlockedPairs(_clock, TimeSpan.FromMinutes(2), capacity: 100);
        var offers = new OfferService(store, orders, positions, blocked, _clock, new OfferOptions());
        var round = new DispatchRound(
            new StraightLineTravelTimeProvider(), _clock, ArrayPool<int>.Shared, ArrayPool<long>.Shared);
        var listener = new RecordingListener();
        var scheduler = new RoundScheduler(orders, positions, round, blocked, offers, listener, _clock, new RoundOptions());
        CancellationToken token = TestContext.Current.CancellationToken;
        var random = new Random(42);
        GeoPoint[] stores = [.. Enumerable.Range(0, 50).Select(_ => RandomPoint(random))];
        long nextId = 0;
        int[] answers = new int[3]; // delivered, declined, ignored

        await RunAsync(WarmUpRounds);
        long before = GC.GetTotalMemory(forceFullCollection: true);
        await RunAsync(MeasuredRounds);
        long growth = GC.GetTotalMemory(forceFullCollection: true) - before;

        // New couriers every round prove that people come and go, not just that nothing happens.
        Assert.True(answers.Min() > WarmUpRounds / 10, $"answers: {string.Join(", ", answers)}");
        Assert.Empty(listener.Failures);
        Assert.True(growth < MarginBytes, $"grew {growth:N0} bytes");
        GC.KeepAlive(scheduler);

        async Task RunAsync(int rounds)
        {
            for (int i = 0; i < rounds; i++)
            {
                for (int n = 0; n < 3; n++)
                {
                    nextId++;
                    positions.Apply(new PositionUpdate(new CourierId(nextId), nextId, 1, RandomPoint(random), _clock.GetUtcNow()));
                    await intake.PlaceAsync(
                        new Order(new OrderId(nextId), stores[random.Next(stores.Length)], _clock.GetUtcNow()), token);
                }

                await scheduler.RunRoundAsync(token);
                await AnswerAsync();
                answers[2] += await offers.ExpireAsync(token);
                _clock.Advance(TimeSpan.FromSeconds(1));
            }
        }

        // Plays the couriers: the outbox tells who got an offer.
        async Task AnswerAsync()
        {
            IReadOnlyList<DispatchEvent> events = await store.ReadUnpublishedAsync(1000, token);
            foreach (Offer offer in events.Select(item => item.Offer).Where(offer => offer.Status == OfferStatus.Pending))
            {
                int answer = random.Next(10);
                if (answer < 7)
                {
                    await offers.AcceptAsync(offer.Id, offer.Courier, offer.Version, token);
                    await offers.CompleteAsync(offer.Id, offer.Courier, token);
                    answers[0]++;
                }
                else if (answer < 9)
                {
                    await offers.DeclineAsync(offer.Id, offer.Courier, offer.Version, token);
                    answers[1]++;
                }
            }

            await store.MarkPublishedAsync(events, _clock.GetUtcNow(), token);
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

        public void Reserve(CourierId courier, DateTimeOffset until)
        {
        }

        public void Release(CourierId courier)
        {
        }
    }
}
