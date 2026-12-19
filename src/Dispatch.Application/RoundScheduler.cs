using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>
/// Runs one round per interval over everything pending, instead of reacting to each order.
/// All buffers are allocated once, at their maximum size, and reused: rounds never overlap.
/// </summary>
public sealed class RoundScheduler
{
    private readonly PendingOrders _orders;
    private readonly IPositionStore _positions;
    private readonly DispatchRound _round;
    private readonly BlockedPairs _blocked;
    private readonly OfferService _offers;
    private readonly IRoundListener _listener;
    private readonly TimeProvider _clock;
    private readonly RoundOptions _options;

    private readonly OrderId[] _orderIds;
    private readonly GeoPoint[] _stores;
    private readonly DateTimeOffset[] _foodReadyAt;
    private readonly CourierId[] _courierIds;
    private readonly GeoPoint[] _courierPositions;
    private readonly int[] _courierByOrder;
    private readonly RoundDecision[] _decisions;
    private readonly int[] _blockedCells;

    public RoundScheduler(
        PendingOrders orders,
        IPositionStore positions,
        DispatchRound round,
        BlockedPairs blocked,
        OfferService offers,
        IRoundListener listener,
        TimeProvider clock,
        RoundOptions options)
    {
        (_orders, _positions, _round) = (orders, positions, round);
        (_blocked, _offers) = (blocked, offers);
        (_listener, _clock, _options) = (listener, clock, options);

        _orderIds = new OrderId[options.MaxOrders];
        _stores = new GeoPoint[options.MaxOrders];
        _foodReadyAt = new DateTimeOffset[options.MaxOrders];
        _courierByOrder = new int[options.MaxOrders];
        _decisions = new RoundDecision[options.MaxOrders];
        _blockedCells = new int[options.MaxBlockedPairs];
        _courierIds = new CourierId[options.MaxCouriers];
        _courierPositions = new GeoPoint[options.MaxCouriers];
    }

    /// <summary>Runs until cancelled. A failed round is reported and the loop goes on.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(_options.WarmUp, _clock, cancellationToken).ConfigureAwait(false);
        await PeriodicLoop.RunAsync(
            _options.Interval, _clock, token => RunRoundAsync(token).AsTask(), _listener.RoundFailed, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Runs a single round. Not reentrant. Returns how many offers it created.</summary>
    public async ValueTask<int> RunRoundAsync(CancellationToken cancellationToken)
    {
        long start = _clock.GetTimestamp();
        _positions.RemoveExpired();

        DateTimeOffset now = _clock.GetUtcNow();
        int orders = _orders.CopyDue(now, now + _options.HoldUntilReadyIn, _orderIds, _stores, _foodReadyAt);
        if (orders == 0)
        {
            return 0;
        }

        int couriers = _positions.CopyCandidates(_stores.AsSpan(0, orders), _courierIds, _courierPositions);
        if (couriers == 0)
        {
            return 0;
        }

        Decision decision = await DecideAsync(orders, couriers, cancellationToken).ConfigureAwait(false);
        int decided = CollectDecisions(orders);
        if (decided == 0)
        {
            return 0;
        }

        int offered = await _offers.OfferAsync(_decisions.AsMemory(0, decided), cancellationToken).ConfigureAwait(false);
        _listener.RoundDecided(new RoundReport(
            decision.Summary, offered, _clock.GetElapsedTime(start), decision.Duration, decision.AllocatedBytes));
        return offered;
    }

    private async ValueTask<Decision> DecideAsync(int orders, int couriers, CancellationToken cancellationToken)
    {
        // The budget interrupts waiting for travel times. The matcher itself is synchronous and is
        // bounded by MaxOrders and MaxCouriers instead.
        using var budget = new CancellationTokenSource(_options.Budget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);

        int blocked = _blocked.CopyCells(_orderIds.AsSpan(0, orders), _courierIds.AsSpan(0, couriers), _blockedCells);
        var request = new RoundRequest(
            _stores.AsMemory(0, orders),
            _foodReadyAt.AsMemory(0, orders),
            _courierPositions.AsMemory(0, couriers),
            _blockedCells.AsMemory(0, blocked));
        try
        {
            long start = _clock.GetTimestamp();
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            ValueTask<AssignmentSummary> pending =
                _round.RunAsync(_options.Policy, request, _courierByOrder.AsMemory(0, orders), linked.Token);
            long? allocated = pending.IsCompleted ? GC.GetAllocatedBytesForCurrentThread() - allocatedBefore : null;
            AssignmentSummary summary = await pending.ConfigureAwait(false);
            return new Decision(summary, _clock.GetElapsedTime(start), allocated);
        }
        catch (OperationCanceledException exception)
            when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The round exceeded its budget of {_options.Budget}.", exception);
        }
    }

    private int CollectDecisions(int orders)
    {
        int decided = 0;
        for (int order = 0; order < orders; order++)
        {
            int courier = _courierByOrder[order];
            if (courier != Assignment.None)
            {
                _decisions[decided++] = new RoundDecision(_orderIds[order], _courierIds[courier]);
            }
        }

        return decided;
    }

    private readonly record struct Decision(AssignmentSummary Summary, TimeSpan Duration, long? AllocatedBytes);
}
