using System.Buffers;
using Dispatch.Adapters.InMemory;
using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Simulator;

/// <summary>
/// Plays customers, kitchens and couriers around the real engine: the same rounds, offers and
/// outbox that run in production. Only the clock, the positions and the answers are made up.
/// </summary>
internal sealed class Simulation : IEventPublisher, IRoundListener
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PositionInterval = TimeSpan.FromSeconds(10);

    /// <summary>Gives up on orders still open this long after the last one arrives.</summary>
    private static readonly TimeSpan DrainLimit = TimeSpan.FromHours(4);

    private readonly City _city;
    private readonly Scenario _scenario;
    private readonly Rules _rules;
    private readonly IEventPublisher? _recorder;
    private readonly SimulatedClock _clock = new(City.Opening);
    private readonly StraightLineTravelTimeProvider _travelTimes = new();
    private readonly H3PositionStore _positions;
    private readonly OrderIntake _intake;
    private readonly OfferService _offers;
    private readonly RoundScheduler _scheduler;
    private readonly EventRelay _relay;

    // What happens next, by time. The second key settles ties, or the order would be arbitrary.
    private readonly PriorityQueue<Func<CancellationToken, Task>, (DateTimeOffset, long)> _agenda = new();
    private readonly GeoPoint[] _places;
    private readonly bool[] _busy;
    private readonly List<int> _foodWait = [];
    private readonly List<int> _courierWait = [];
    private long _lastAction;
    private long _lastSequence;
    private int _delivered;
    private int _offersSent;

    public Simulation(Scenario scenario, Rules rules, IEventPublisher? recorder = null)
    {
        _city = new City(scenario);
        (_scenario, _rules, _recorder) = (scenario, rules, recorder);
        _places = [.. _city.Couriers];
        _busy = new bool[_places.Length];

        var rounds = new RoundOptions
        {
            Policy = rules.Policy,
            Interval = Step,
            HoldUntilReadyIn = TimeSpan.FromMinutes(rules.HoldMinutes),
        };
        var options = new OfferOptions();
        var orders = new PendingOrders(Math.Max(1, _city.Orders.Count));
        var blocked = new BlockedPairs(_clock, options.RefusalCooldown, rounds.MaxBlockedPairs);
        var store = new InMemoryOfferStore(new OfferStoreLimits());
        var round = new DispatchRound(
            _travelTimes, _clock, ArrayPool<int>.Shared, ArrayPool<long>.Shared, maxTravel: TimeSpan.FromMinutes(30));
        _positions = new H3PositionStore(_clock, new PositionStoreOptions { Capacity = _places.Length });
        _intake = new OrderIntake(orders, store);
        _offers = new OfferService(store, orders, _positions, blocked, _clock, options);
        _scheduler = new RoundScheduler(orders, _positions, round, blocked, _offers, this, _clock, rounds);
        _relay = new EventRelay(store, this, _clock);
    }

    public async Task<SimulationReport> RunAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset end = City.Opening.AddMinutes(_scenario.Minutes) + DrainLimit;
        int placed = 0;
        for (int second = 0; _delivered < _city.Orders.Count && _clock.GetUtcNow() < end; second++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateTimeOffset now = _clock.GetUtcNow();
            for (; placed < _city.Orders.Count && _city.Orders[placed].PlacedAt <= now; placed++)
            {
                await _intake.PlaceAsync(_city.Orders[placed].Order, cancellationToken).ConfigureAwait(false);
            }

            while (_agenda.TryPeek(out _, out (DateTimeOffset At, long) next) && next.At <= now)
            {
                await _agenda.Dequeue()(cancellationToken).ConfigureAwait(false);
            }

            if (second % (int)PositionInterval.TotalSeconds == 0)
            {
                ReportPositions();
            }

            await _offers.ExpireAsync(cancellationToken).ConfigureAwait(false);
            await _scheduler.RunRoundAsync(cancellationToken).ConfigureAwait(false);
            await _relay.RunOnceAsync(cancellationToken).ConfigureAwait(false);
            _clock.Advance(Step);
        }

        return new SimulationReport(_rules.Policy, _foodWait, _courierWait, _city.Orders.Count, _delivered, _offersSent);
    }

    /// <summary>Couriers learn about their offers from the outbox, like everybody else.</summary>
    public async ValueTask PublishAsync(IReadOnlyList<DispatchEvent> events, CancellationToken cancellationToken)
    {
        if (_recorder is not null)
        {
            await _recorder.PublishAsync(events, cancellationToken).ConfigureAwait(false);
        }

        foreach (DispatchEvent item in events)
        {
            if (item.Offer.Status == OfferStatus.Pending)
            {
                _offersSent++;
                PlanAnswer(item.Offer);
            }
        }
    }

    public void RoundDecided(in AssignmentSummary summary, int offered)
    {
        // The report looks at what really happened, not at what each round expected.
    }

    public void RoundFailed(Exception exception) =>
        throw new InvalidOperationException("A round failed during the simulation.", exception);

    private void PlanAnswer(Offer offer)
    {
        (CourierAnswer answer, TimeSpan delay) = _city.AnswerOf(offer.Courier, offer.Order);
        switch (answer)
        {
            case CourierAnswer.Accept:
                Plan(delay, token => AcceptAsync(offer, token));
                break;
            case CourierAnswer.Decline:
                Plan(delay, token => _offers.DeclineAsync(offer.Id, offer.Courier, offer.Version, token).AsTask());
                break;
            case CourierAnswer.Ignore:
                break; // the engine finds out by itself
        }
    }

    private async Task AcceptAsync(Offer offer, CancellationToken cancellationToken)
    {
        OfferResult result = await _offers
            .AcceptAsync(offer.Id, offer.Courier, offer.Version, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Changed)
        {
            throw new InvalidOperationException($"The engine refused an answer in time: {result.Outcome}.");
        }

        int courier = (int)offer.Courier.Value;
        SimulatedOrder order = _city.Orders[(int)offer.Order.Value - 1];
        DateTimeOffset now = _clock.GetUtcNow();
        Pickup pickup = Pickup.At(
            await TravelAsync(_places[courier], order.Order.Store, cancellationToken).ConfigureAwait(false),
            (int)(order.Order.FoodReadyAt - now).TotalSeconds);
        int delivery = await TravelAsync(order.Order.Store, order.Customer, cancellationToken).ConfigureAwait(false);

        // Counted since the food got ready, so the time spent looking for a courier is included.
        _foodWait.Add((int)pickup.FoodWaitSeconds);
        _courierWait.Add((int)pickup.CourierWaitSeconds);
        _busy[courier] = true;
        Plan(TimeSpan.FromSeconds(pickup.DepartureSeconds + delivery), token => DeliverAsync(offer, order.Customer, token));
    }

    private async Task DeliverAsync(Offer offer, GeoPoint customer, CancellationToken cancellationToken)
    {
        await _offers.CompleteAsync(offer.Id, offer.Courier, cancellationToken).ConfigureAwait(false);
        int courier = (int)offer.Courier.Value;
        _places[courier] = customer;
        _busy[courier] = false;
        _delivered++;
        ReportPosition(courier);
    }

    private void ReportPositions()
    {
        for (int courier = 0; courier < _places.Length; courier++)
        {
            if (!_busy[courier])
            {
                ReportPosition(courier);
            }
        }
    }

    private void ReportPosition(int courier) => _positions.Apply(new PositionUpdate(
        new CourierId(courier), Session: 1, ++_lastSequence, _places[courier], _clock.GetUtcNow()));

    private async ValueTask<int> TravelAsync(GeoPoint from, GeoPoint to, CancellationToken cancellationToken)
    {
        int[] seconds = new int[1];
        await _travelTimes
            .FillTravelSecondsAsync(new[] { from }, new[] { to }, seconds, cancellationToken)
            .ConfigureAwait(false);
        return seconds[0];
    }

    private void Plan(TimeSpan delay, Func<CancellationToken, Task> action) =>
        _agenda.Enqueue(action, (_clock.GetUtcNow() + delay, ++_lastAction));
}
