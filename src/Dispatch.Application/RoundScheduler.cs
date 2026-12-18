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

    public RoundScheduler(
        PendingOrders orders,
        IPositionStore positions,
        DispatchRound round,
        IRoundListener listener,
        TimeProvider clock,
        RoundOptions options)
    {
        (_orders, _positions, _round, _listener, _clock, _options) = (orders, positions, round, listener, clock, options);

        _orderIds = new OrderId[options.MaxOrders];
        _stores = new GeoPoint[options.MaxOrders];
        _foodReadyAt = new DateTimeOffset[options.MaxOrders];
        _courierByOrder = new int[options.MaxOrders];
        _decisions = new RoundDecision[options.MaxOrders];
        _courierIds = new CourierId[options.MaxCouriers];
        _courierPositions = new GeoPoint[options.MaxCouriers];
    }

    /// <summary>Runs until cancelled. A failed round is reported and the loop goes on.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // PeriodicTimer never overlaps ticks: if a round is late, missed ticks collapse into one.
        using var timer = new PeriodicTimer(_options.Interval, _clock);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await RunRoundAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _listener.RoundFailed(exception);
            }
        }
    }

    /// <summary>Runs a single round. Not reentrant. Returns how many orders got a courier.</summary>
    public async ValueTask<int> RunRoundAsync(CancellationToken cancellationToken)
    {
        _positions.RemoveExpired();

        int orders = _orders.CopyDue(_clock.GetUtcNow() + _options.HoldUntilReadyIn, _orderIds, _stores, _foodReadyAt);
        if (orders == 0)
        {
            return 0;
        }

        int couriers = _positions.CopyCandidates(_stores.AsSpan(0, orders), _courierIds, _courierPositions);
        if (couriers == 0)
        {
            return 0;
        }

        AssignmentSummary summary = await DecideAsync(orders, couriers, cancellationToken).ConfigureAwait(false);
        int decided = CollectDecisions(orders);
        if (decided == 0)
        {
            return 0;
        }

        await _listener
            .RoundDecidedAsync(_decisions.AsMemory(0, decided), summary, cancellationToken)
            .ConfigureAwait(false);

        // Only after the listener took over: a failure above leaves orders and couriers untouched.
        foreach (RoundDecision decision in _decisions.AsSpan(0, decided))
        {
            _positions.SetReserved(decision.Courier, reserved: true);
        }

        _orders.Remove(_decisions.AsSpan(0, decided));
        return decided;
    }

    private async ValueTask<AssignmentSummary> DecideAsync(int orders, int couriers, CancellationToken cancellationToken)
    {
        // The budget interrupts waiting for travel times. The matcher itself is synchronous and is
        // bounded by MaxOrders and MaxCouriers instead.
        using var budget = new CancellationTokenSource(_options.Budget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);

        var request = new RoundRequest(
            _stores.AsMemory(0, orders), _foodReadyAt.AsMemory(0, orders), _courierPositions.AsMemory(0, couriers));
        try
        {
            return await _round
                .RunAsync(_options.Policy, request, _courierByOrder.AsMemory(0, orders), linked.Token)
                .ConfigureAwait(false);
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
}
