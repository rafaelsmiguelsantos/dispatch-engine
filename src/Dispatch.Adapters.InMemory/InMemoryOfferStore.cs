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
    private readonly Dictionary<OrderId, (Order Order, long Arrival)> _orders = [];
    private readonly Dictionary<OfferId, Offer> _offers = [];

    // The order stays here after delivery, so it is never offered again. The courier does not.
    private readonly Dictionary<OrderId, OfferId> _offerByOrder = [];
    private readonly Dictionary<CourierId, OfferId> _offerByCourier = [];
    private readonly Queue<OfferId> _closed = new();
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
            if (!_orders.TryGetValue(order.Id, out (Order Order, long Arrival) saved))
            {
                if (_orders.Count >= limits.MaxOrders)
                {
                    throw new InvalidOperationException("The store is at its limit of orders.");
                }

                saved = (order, ++_lastArrival);
                _orders.Add(order.Id, saved);
            }

            return ValueTask.FromResult(new SavedOrder(saved.Order, IsOpen(order.Id)));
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
                if (_offerByOrder.ContainsKey(offer.Order) || _offerByCourier.ContainsKey(offer.Courier))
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

    private bool IsOpen(OrderId order) =>
        !_offerByOrder.TryGetValue(order, out OfferId id) || _offers[id].Status == OfferStatus.Pending;

    private void Save(Offer offer, DateTimeOffset now)
    {
        _offers[offer.Id] = offer;
        Record(offer, now);
        if (offer.Status == OfferStatus.Accepted)
        {
            return;
        }

        _offerByCourier.Remove(offer.Courier);
        if (offer.Status != OfferStatus.Completed)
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
        if (offer.Status == OfferStatus.Completed)
        {
            _offerByOrder.Remove(offer.Order);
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
}
