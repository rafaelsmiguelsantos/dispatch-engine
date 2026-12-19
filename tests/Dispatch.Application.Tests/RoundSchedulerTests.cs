using Dispatch.Domain;
using Dispatch.Tests.Shared;
using Xunit;

namespace Dispatch.Application.Tests;

public sealed class RoundSchedulerTests
{
    [Fact]
    public async Task First_round_waits_for_the_couriers_to_reconnect()
    {
        var engine = new EngineFixture(new ConstantTravelTimes(60), warmUp: TimeSpan.FromSeconds(5));
        engine.SeeCourier(1);
        await engine.PlaceAsync(10);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task loop = engine.Scheduler.RunAsync(stop.Token);

        engine.Clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Empty(await engine.PendingOffersAsync());
        for (int i = 0; i < 20 && (await engine.PendingOffersAsync()).Length == 0; i++)
        {
            engine.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Single(await engine.PendingOffersAsync());
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Offered_order_and_courier_stay_out_of_the_next_rounds()
    {
        EngineFixture engine = Create(travel: [60]);
        engine.SeeCourier(1);
        await engine.PlaceAsync(10);
        await engine.PlaceAsync(11, readyInMinutes: 60); // on hold, so the stub sees a 1 x 1 round
        Assert.Equal([(10, 1)], await engine.RoundAsync());

        await engine.PlaceAsync(12);
        Assert.Equal(0, await engine.Scheduler.RunRoundAsync(Token));
        Assert.Equal(1, engine.Listener.Offered);
        Assert.Equal(3, engine.Pending.Count);
    }

    [Fact]
    public async Task Order_is_held_until_its_food_is_close_to_ready()
    {
        EngineFixture engine = Create(travel: [60]);
        await engine.PlaceAsync(10, readyInMinutes: 10);
        engine.SeeCourier(1);
        Assert.Empty(await engine.RoundAsync());

        engine.Clock.Advance(TimeSpan.FromMinutes(2));
        engine.SeeCourier(1);
        Assert.Equal([(10, 1)], await engine.RoundAsync());
    }

    [Fact]
    public async Task Round_reports_how_long_it_took_and_what_it_allocated()
    {
        // The stub moves the clock, as if answering took 300 ms.
        EngineFixture engine = null!;
        engine = new EngineFixture(new StubTravelTimes([60], before: _ =>
        {
            engine.Clock.Advance(TimeSpan.FromMilliseconds(300));
            return Task.CompletedTask;
        }));
        await engine.OfferAsync(order: 10, courier: 1);

        RoundReport report = engine.Listener.Last;
        Assert.Equal((1, 1), (report.Offered, report.Summary.AssignedOrders));
        Assert.Equal((300, 300), (report.DecisionDuration.TotalMilliseconds, report.Duration.TotalMilliseconds));
        Assert.NotNull(report.DecisionAllocatedBytes);
    }

    [Fact]
    public async Task Allocation_is_unknown_when_the_round_waits_for_travel_times()
    {
        var answer = new TaskCompletionSource();
        var engine = new EngineFixture(new StubTravelTimes([60], before: _ => answer.Task));
        engine.SeeCourier(1);
        await engine.PlaceAsync(10);
        ValueTask<int> round = engine.Scheduler.RunRoundAsync(Token);
        answer.SetResult();
        Assert.Equal(1, await round);

        Assert.Null(engine.Listener.Last.DecisionAllocatedBytes);
    }

    [Fact]
    public async Task Silent_courier_gets_nothing()
    {
        EngineFixture engine = Create(travel: [60]);
        engine.SeeCourier(1);
        await engine.PlaceAsync(10);
        engine.Clock.Advance(TimeSpan.FromSeconds(31));

        Assert.Empty(await engine.RoundAsync());
        Assert.Equal(1, engine.Pending.Count);
    }

    [Fact]
    public async Task Courier_beyond_the_travel_limit_gets_nothing()
    {
        EngineFixture engine = Create(travel: [601], maxTravel: TimeSpan.FromMinutes(10));
        engine.SeeCourier(1);
        await engine.PlaceAsync(10);

        Assert.Empty(await engine.RoundAsync());
    }

    [Fact]
    public async Task Failed_handover_keeps_the_order_pending_and_the_courier_free()
    {
        EngineFixture engine = Create(travel: [60]);
        engine.SeeCourier(1);
        await engine.PlaceAsync(10);
        engine.Offers.FailBefore = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.Scheduler.RunRoundAsync(Token).AsTask());

        Assert.Equal([(10, 1)], await engine.RoundAsync());
    }

    [Fact]
    public async Task Loop_survives_a_round_over_budget_and_decides_in_the_next_one()
    {
        int calls = 0;
        EngineFixture engine = Create(
            travel: [60], before: token => ++calls == 1 ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask);
        engine.SeeCourier(1);
        await engine.PlaceAsync(10);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task loop = engine.Scheduler.RunAsync(stop.Token);

        while (engine.Memory.OfferCount == 0)
        {
            engine.Clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, Token);
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        Assert.IsType<TimeoutException>(Assert.Single(engine.Listener.Failures));
    }

    [Fact]
    public void Pending_orders_are_bounded_and_unique()
    {
        var orders = new PendingOrders(capacity: 3);
        Assert.Equal(AddOrderResult.Added, Add(1));
        Assert.Equal(AddOrderResult.Duplicate, Add(1));
        Assert.Equal(AddOrderResult.Added, Add(2));
        Assert.Equal(AddOrderResult.Added, Add(3));
        Assert.Equal(AddOrderResult.Full, Add(4));

        orders.Remove(new OrderId(2));
        orders.Remove(new OrderId(2));
        Assert.Equal(AddOrderResult.Added, Add(4));
        var ids = new OrderId[3];
        Assert.Equal(3, orders.CopyDue(default, default, ids, new GeoPoint[3], new DateTimeOffset[3]));
        Assert.Equal([1, 3, 4], ids.Select(id => id.Value));
        Assert.Throws<ArgumentException>(() => orders.TryAdd(new Order(new OrderId(5), new GeoPoint(91, 0), default)));

        AddOrderResult Add(long id) => orders.TryAdd(new Order(new OrderId(id), EngineFixture.Store, default));
    }

    private static EngineFixture Create(
        int[] travel, Func<CancellationToken, Task>? before = null, TimeSpan? maxTravel = null) =>
        new(new StubTravelTimes(travel, before), maxTravel);
}
