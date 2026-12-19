using System.Buffers;
using Dispatch.Adapters.InMemory;
using Dispatch.Domain;
using Dispatch.Tests.Shared;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Dispatch.Application.Tests;

/// <summary>The whole engine in memory, with a controlled clock. Every courier stands at the store.</summary>
internal sealed class EngineFixture
{
    public static readonly GeoPoint Store = new(-23.5503, -46.6339);

    private long _sequence;

    public EngineFixture(ITravelTimeProvider travelTimes, TimeSpan? maxTravel = null, EngineFixture? restartedFrom = null, TimeSpan warmUp = default)
    {
        Clock = restartedFrom?.Clock ?? new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 20, 0, 0, TimeSpan.Zero));
        Memory = restartedFrom?.Memory ?? new InMemoryOfferStore(new OfferStoreLimits());
        Offers = new FlakyStore(Memory);
        Positions = new H3PositionStore(Clock, new PositionStoreOptions { Capacity = 10 });
        Intake = new OrderIntake(Pending, Offers);
        var blocked = new BlockedPairs(Clock, Options.RefusalCooldown, capacity: 10);
        Service = new OfferService(Offers, Pending, Positions, blocked, Clock, Options);
        Scheduler = new RoundScheduler(
            Pending,
            Positions,
            new DispatchRound(travelTimes, Clock, ArrayPool<int>.Shared, ArrayPool<long>.Shared, maxTravel),
            blocked,
            Service,
            Listener,
            Clock,
            new RoundOptions { WarmUp = warmUp });
    }

    public OfferOptions Options { get; } = new();

    public FakeTimeProvider Clock { get; }

    public InMemoryOfferStore Memory { get; }

    public FlakyStore Offers { get; }

    public H3PositionStore Positions { get; }

    public PendingOrders Pending { get; } = new(capacity: 3);

    public RecordingListener Listener { get; } = new();

    public OrderIntake Intake { get; }

    public OfferService Service { get; }

    public RoundScheduler Scheduler { get; }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void SeeCourier(long id) => Assert.Equal(
        PositionResult.Accepted,
        Positions.Apply(new PositionUpdate(new CourierId(id), 1, Clock.GetUtcNow().Ticks + ++_sequence, Store, Clock.GetUtcNow())));

    public async Task<AddOrderResult> PlaceAsync(long id, int readyInMinutes = 0) =>
        await Intake.PlaceAsync(new Order(new OrderId(id), Store, Clock.GetUtcNow().AddMinutes(readyInMinutes)), Token);

    /// <summary>Runs a round and returns the pending offers after it, as (order, courier).</summary>
    public async Task<(long Order, long Courier)[]> RoundAsync()
    {
        await Scheduler.RunRoundAsync(Token);
        return [.. (await PendingOffersAsync()).Select(offer => (offer.Order.Value, offer.Courier.Value))];
    }

    public async Task<Offer[]> PendingOffersAsync() =>
        [.. (await Memory.LoadActiveAsync(Token)).LiveOffers.Where(offer => offer.Status == OfferStatus.Pending)];

    public async Task<Offer> OfferAsync(long order, long courier)
    {
        SeeCourier(courier);
        await PlaceAsync(order);
        Assert.Equal([(order, courier)], await RoundAsync());
        return Assert.Single(await PendingOffersAsync());
    }
}

/// <summary>Everybody takes the same time to every store, whatever the size of the round.</summary>
internal sealed class ConstantTravelTimes(int seconds) : ITravelTimeProvider
{
    public ValueTask FillTravelSecondsAsync(
        ReadOnlyMemory<GeoPoint> couriers,
        ReadOnlyMemory<GeoPoint> stores,
        Memory<int> travelSeconds,
        CancellationToken cancellationToken)
    {
        travelSeconds.Span.Fill(seconds);
        return ValueTask.CompletedTask;
    }
}
