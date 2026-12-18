using System.Buffers;
using System.Collections.Concurrent;
using Dispatch.Adapters.InMemory;
using Dispatch.Domain;
using Dispatch.Tests.Shared;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Dispatch.Application.Tests;

public sealed class RoundSchedulerTests
{
    private static readonly GeoPoint Store = new(-23.5503, -46.6339);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 20, 0, 0, TimeSpan.Zero));
    private readonly PendingOrders _orders = new(capacity: 3);
    private readonly RecordingListener _listener = new();
    private readonly H3PositionStore _positions;

    public RoundSchedulerTests() => _positions = new H3PositionStore(_clock, new PositionStoreOptions { Capacity = 10 });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Decided_orders_leave_and_the_courier_is_not_offered_twice()
    {
        RoundScheduler scheduler = CreateScheduler(travel: [60]);
        AddCourier(1);
        AddOrder(10, readyInMinutes: 0);
        AddOrder(11, readyInMinutes: 60); // on hold, so the stub sees a 1 x 1 round

        Assert.Equal(1, await scheduler.RunRoundAsync(Token));
        Assert.Equal([new RoundDecision(new OrderId(10), new CourierId(1))], _listener.Decisions);

        AddOrder(12, readyInMinutes: 0);
        Assert.Equal(0, await scheduler.RunRoundAsync(Token));
        Assert.Equal(2, _orders.Count);
    }

    [Fact]
    public async Task Order_is_held_until_its_food_is_close_to_ready()
    {
        RoundScheduler scheduler = CreateScheduler(travel: [60]);
        AddOrder(10, readyInMinutes: 10);
        AddCourier(1);
        Assert.Equal(0, await scheduler.RunRoundAsync(Token));

        _clock.Advance(TimeSpan.FromMinutes(2));
        AddCourier(1);
        Assert.Equal(1, await scheduler.RunRoundAsync(Token));
    }

    [Fact]
    public async Task Silent_courier_gets_nothing()
    {
        RoundScheduler scheduler = CreateScheduler(travel: [60]);
        AddCourier(1);
        AddOrder(10, readyInMinutes: 0);
        _clock.Advance(TimeSpan.FromSeconds(31));

        Assert.Equal(0, await scheduler.RunRoundAsync(Token));
        Assert.Equal(1, _orders.Count);
    }

    [Fact]
    public async Task Courier_beyond_the_travel_limit_gets_nothing()
    {
        RoundScheduler scheduler = CreateScheduler(travel: [601], maxTravel: TimeSpan.FromMinutes(10));
        AddCourier(1);
        AddOrder(10, readyInMinutes: 0);

        Assert.Equal(0, await scheduler.RunRoundAsync(Token));
    }

    [Fact]
    public async Task Failed_handover_keeps_the_order_pending_and_the_courier_free()
    {
        RoundScheduler scheduler = CreateScheduler(travel: [60]);
        AddCourier(1);
        AddOrder(10, readyInMinutes: 0);
        _listener.FailNext = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => scheduler.RunRoundAsync(Token).AsTask());

        Assert.Equal(1, await scheduler.RunRoundAsync(Token));
    }

    [Fact]
    public async Task Loop_survives_a_round_over_budget_and_decides_in_the_next_one()
    {
        int calls = 0;
        RoundScheduler scheduler = CreateScheduler(
            travel: [60], before: token => ++calls == 1 ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask);
        AddCourier(1);
        AddOrder(10, readyInMinutes: 0);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task loop = scheduler.RunAsync(stop.Token);

        while (_listener.Decisions.IsEmpty)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, Token);
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        Assert.IsType<TimeoutException>(Assert.Single(_listener.Failures));
    }

    [Fact]
    public void Pending_orders_are_bounded_and_unique()
    {
        Assert.Equal(AddOrderResult.Added, AddOrder(1, 0));
        Assert.Equal(AddOrderResult.Duplicate, AddOrder(1, 0));
        Assert.Equal(AddOrderResult.Added, AddOrder(2, 0));
        Assert.Equal(AddOrderResult.Added, AddOrder(3, 0));
        Assert.Equal(AddOrderResult.Full, AddOrder(4, 0));

        _orders.Remove([new RoundDecision(new OrderId(2), default)]);
        Assert.Equal(AddOrderResult.Added, AddOrder(4, 0));
        var ids = new OrderId[3];
        Assert.Equal(3, _orders.CopyDue(_clock.GetUtcNow(), ids, new GeoPoint[3], new DateTimeOffset[3]));
        Assert.Equal([1, 3, 4], ids.Select(id => id.Value));
        Assert.Throws<ArgumentException>(() => _orders.TryAdd(new Order(new OrderId(5), new GeoPoint(91, 0), default)));
    }

    private RoundScheduler CreateScheduler(
        int[] travel, Func<CancellationToken, Task>? before = null, TimeSpan? maxTravel = null) => new(
            _orders,
            _positions,
            new DispatchRound(new StubTravelTimes(travel, before), _clock, ArrayPool<int>.Shared, ArrayPool<long>.Shared, maxTravel),
            _listener,
            _clock,
            new RoundOptions());

    private void AddCourier(long id) => Assert.Equal(
        PositionResult.Accepted,
        _positions.Apply(new PositionUpdate(new CourierId(id), 1, _clock.GetUtcNow().Ticks, Store, _clock.GetUtcNow())));

    private AddOrderResult AddOrder(long id, int readyInMinutes) =>
        _orders.TryAdd(new Order(new OrderId(id), Store, _clock.GetUtcNow().AddMinutes(readyInMinutes)));

    private sealed class RecordingListener : IRoundListener
    {
        public ConcurrentQueue<RoundDecision> Decisions { get; } = new();

        public ConcurrentQueue<Exception> Failures { get; } = new();

        public bool FailNext { get; set; }

        public ValueTask RoundDecidedAsync(
            ReadOnlyMemory<RoundDecision> decisions, AssignmentSummary summary, CancellationToken cancellationToken)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("Handover failed.");
            }

            foreach (RoundDecision decision in decisions.Span)
            {
                Decisions.Enqueue(decision);
            }

            return ValueTask.CompletedTask;
        }

        public void RoundFailed(Exception exception) => Failures.Enqueue(exception);
    }
}
