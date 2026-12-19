using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Adapters.InMemory;

/// <summary>
/// Orders, offers and outbox in memory: the default, for running without a database. One lock plays
/// the role of the transaction. Everything is lost when the process stops.
/// </summary>
public sealed class InMemoryOfferStore(OfferStoreLimits limits) : IOfferStore, IEventLog
{
    private readonly Lock _gate = new();
    private readonly Dictionary<OrderId, SavedEntry> _orders = [];
    private readonly Dictionary<OfferId, Offer> _offers = [];

    // The order stays here after delivery, so it is never offered again. The courier does not.
    private readonly Dictionary<OrderId, OfferId> _offerByOrder = [];
    private readonly Dictionary<CourierId, OfferId> _offerByCourier = [];
    private readonly Queue<OfferId> _closed = new();
    private readonly Queue<OrderId> _cancelled = new();
    private readonly List<DispatchEvent> _unpublished = [];
    private long _lastArrival;
    private long _lastEventId;

    /// <summary>Offers held, live or closed.</summary>
    public int OfferCount
    {
        get
        {
            lock (_gate)
            {
                return _offers.Count;
            }
        }
    }

    public ValueTask<SavedOrder> AddOrderAsync(Order order, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_orders.TryGetValue(order.Id, out SavedEntry saved))
            {
                if (_orders.Count >= limits.MaxOrders)
                {
                    throw new InvalidOperationException("The store is at its limit of orders.");
                }

                saved = new SavedEntry(order, ++_lastArrival, Cancelled: false);
                _orders.Add(order.Id, saved);
            }

            return ValueTask.FromResult(new SavedOrder(saved.Order, IsOpen(order.Id), saved.Cancelled));
        }
    }

    public ValueTask<CourierOffer?> FindByCourierAsync(CourierId courier, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_offerByCourier.TryGetValue(courier, out OfferId id))
            {
                return ValueTask.FromResult<CourierOffer?>(null);
            }

            Offer offer = _offers[id];
            return ValueTask.FromResult<CourierOffer?>(new CourierOffer(offer, _orders[offer.Order].Order));
        }
    }

    public ValueTask<ActiveCommitments> LoadActiveAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(new ActiveCommitments(
                [.. _orders.Values.Where(entry => IsOpen(entry.Order.Id)).OrderBy(entry => entry.Arrival).Select(entry => entry.Order)],
                [.. _offerByCourier.Values.Select(id => _offers[id])]));
        }
    }

    public ValueTask<ActiveCommitments> LookUpAsync(
        IReadOnlyCollection<OrderId> orders, IReadOnlyCollection<CourierId> couriers, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            HashSet<OfferId> live = [];
            foreach (OrderId order in orders)
            {
                if (_offerByOrder.TryGetValue(order, out OfferId id) && _offers[id].IsLive)
                {
                    live.Add(id);
                }
            }

            foreach (CourierId courier in couriers)
            {
                if (_offerByCourier.TryGetValue(courier, out OfferId id))
                {
                    live.Add(id);
                }
            }

            return ValueTask.FromResult(new ActiveCommitments(
                [.. orders.Where(id => _orders.ContainsKey(id) && IsOpen(id)).Select(id => _orders[id].Order)],
                [.. live.Select(id => _offers[id])]));
        }
    }

    public ValueTask<CancelResult> CancelOrderAsync(
        OrderId id, string owner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_orders.TryGetValue(id, out SavedEntry saved) || saved.Order.Owner != owner)
            {
                return ValueTask.FromResult(new CancelResult(CancelOutcome.NotFound));
            }

            Offer? last = _offerByOrder.TryGetValue(id, out OfferId offerId) ? _offers[offerId] : null;
            if (saved.Cancelled)
            {
                return ValueTask.FromResult(new CancelResult(CancelOutcome.Cancelled, last));
            }

            if (last is { } offer)
            {
                OfferResult result = offer.Cancel();
                if (!result.Changed)
                {
                    return ValueTask.FromResult(new CancelResult(CancelOutcome.TooLate));
                }

                EnsureRoomForEvents(1);
                Save(result.Offer, now);
                last = result.Offer;
            }

            _orders[id] = saved with { Cancelled = true };
            _cancelled.Enqueue(id);
            if (_cancelled.Count > limits.MaxClosedOffers)
            {
                _orders.Remove(_cancelled.Dequeue());
            }

            return ValueTask.FromResult(new CancelResult(CancelOutcome.Cancelled, last));
        }
    }

    public ValueTask<IReadOnlySet<OfferId>> CreateAsync(
        ReadOnlyMemory<Offer> offers, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var created = new HashSet<OfferId>(offers.Length);
        lock (_gate)
        {
            EnsureRoomForEvents(offers.Length);
            foreach (Offer offer in offers.Span)
            {
                if (!_orders.ContainsKey(offer.Order))
                {
                    throw new InvalidOperationException($"Order {offer.Order.Value} was never saved.");
                }
            }

            foreach (Offer offer in offers.Span)
            {
                if (_orders[offer.Order].Cancelled || _offerByOrder.ContainsKey(offer.Order) || _offerByCourier.ContainsKey(offer.Courier))
                {
                    continue;
                }

                _offerByOrder.Add(offer.Order, offer.Id);
                _offerByCourier.Add(offer.Courier, offer.Id);
                _offers.Add(offer.Id, offer);
                Record(offer, now);
                created.Add(offer.Id);
            }
        }

        return ValueTask.FromResult<IReadOnlySet<OfferId>>(created);
    }

    public ValueTask<OfferResult> ChangeAsync(
        OfferId id, Func<Offer, OfferResult> change, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_offers.TryGetValue(id, out Offer offer))
            {
                return ValueTask.FromResult(OfferResult.NotFound);
            }

            OfferResult result = change(offer);
            if (result.Changed)
            {
                EnsureRoomForEvents(1);
                Save(result.Offer, now);
            }

            return ValueTask.FromResult(result);
        }
    }

    public ValueTask<IReadOnlyList<Offer>> ExpireAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<Offer> expired = [];
        lock (_gate)
        {
            foreach (OfferId id in _offerByCourier.Values)
            {
                OfferResult result = _offers[id].Expire(now);
                if (result.Changed)
                {
                    expired.Add(result.Offer);
                }
            }

            EnsureRoomForEvents(expired.Count);
            foreach (Offer offer in expired)
            {
                Save(offer, now);
            }
        }

        return ValueTask.FromResult<IReadOnlyList<Offer>>(expired);
    }

    public ValueTask<IReadOnlyList<DispatchEvent>> ReadUnpublishedAsync(int max, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<DispatchEvent>>(
                _unpublished.GetRange(0, Math.Min(max, _unpublished.Count)));
        }
    }

    public ValueTask MarkPublishedAsync(
        IReadOnlyList<DispatchEvent> events, DateTimeOffset now, CancellationToken cancellationToken)
    {
        HashSet<long> ids = [.. events.Select(published => published.Id)];
        lock (_gate)
        {
            _unpublished.RemoveAll(waiting => ids.Contains(waiting.Id));
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Nothing to do: in memory an event leaves as soon as it is published.</summary>
    public ValueTask<int> DeletePublishedAsync(DateTimeOffset before, int max, CancellationToken cancellationToken) =>
        ValueTask.FromResult(0);

    private bool IsOpen(OrderId order) =>
        !_orders[order].Cancelled
        && (!_offerByOrder.TryGetValue(order, out OfferId id) || _offers[id].Status == OfferStatus.Pending);

    private void Save(Offer offer, DateTimeOffset now)
    {
        bool wasLive = _offers[offer.Id].IsLive;
        _offers[offer.Id] = offer;
        Record(offer, now);
        if (offer.IsLive || !wasLive) // a late delivery report changes an offer already closed
        {
            return;
        }

        _offerByCourier.Remove(offer.Courier);
        if (offer.Status is OfferStatus.Declined or OfferStatus.Expired)
        {
            _offerByOrder.Remove(offer.Order);
        }

        _closed.Enqueue(offer.Id);
        if (_closed.Count > limits.MaxClosedOffers)
        {
            Forget(_closed.Dequeue());
        }
    }

    private void Forget(OfferId id)
    {
        _offers.Remove(id, out Offer offer);
        if (offer.Status is OfferStatus.Declined or OfferStatus.Expired)
        {
            return; // the order lives on
        }

        _offerByOrder.Remove(offer.Order);
        if (offer.Status != OfferStatus.Cancelled) // cancelled orders leave through their own queue
        {
            _orders.Remove(offer.Order);
        }
    }

    private void Record(Offer offer, DateTimeOffset now) =>
        _unpublished.Add(new DispatchEvent(++_lastEventId, offer, now));

    private void EnsureRoomForEvents(int count)
    {
        if (_unpublished.Count + count > limits.MaxUnpublishedEvents)
        {
            throw new InvalidOperationException("Too many events are waiting for publication.");
        }
    }

    private readonly record struct SavedEntry(Order Order, long Arrival, bool Cancelled);
}
