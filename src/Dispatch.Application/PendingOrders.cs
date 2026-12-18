using Dispatch.Domain;

namespace Dispatch.Application;

public enum AddOrderResult
{
    Added,
    Duplicate,
    Full,
}

/// <summary>Orders without a courier, in arrival order. Thread-safe and bounded.</summary>
public sealed class PendingOrders
{
    private readonly Lock _gate = new();
    private readonly Order[] _orders;
    private readonly HashSet<OrderId> _ids;
    private int _count;

    public PendingOrders(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _orders = new Order[capacity];
        _ids = new HashSet<OrderId>(capacity);
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public AddOrderResult TryAdd(in Order order)
    {
        if (!order.Store.IsValid)
        {
            throw new ArgumentException("The store position is not a valid coordinate.", nameof(order));
        }

        lock (_gate)
        {
            if (_ids.Contains(order.Id))
            {
                return AddOrderResult.Duplicate;
            }

            if (_count == _orders.Length)
            {
                return AddOrderResult.Full;
            }

            _ids.Add(order.Id);
            _orders[_count++] = order;
            return AddOrderResult.Added;
        }
    }

    /// <summary>
    /// Copies the orders ready by <paramref name="readyBy"/>, in arrival order, until the
    /// destination is full. The others stay on hold. Returns how many were copied.
    /// </summary>
    public int CopyDue(
        DateTimeOffset readyBy, Span<OrderId> ids, Span<GeoPoint> stores, Span<DateTimeOffset> foodReadyAt)
    {
        lock (_gate)
        {
            int copied = 0;
            for (int i = 0; i < _count && copied < ids.Length; i++)
            {
                ref readonly Order order = ref _orders[i];
                if (order.FoodReadyAt <= readyBy)
                {
                    ids[copied] = order.Id;
                    stores[copied] = order.Store;
                    foodReadyAt[copied] = order.FoodReadyAt;
                    copied++;
                }
            }

            return copied;
        }
    }

    public void Remove(ReadOnlySpan<RoundDecision> decided)
    {
        lock (_gate)
        {
            foreach (RoundDecision decision in decided)
            {
                _ids.Remove(decision.Order);
            }

            // One pass that closes the gaps and keeps arrival order.
            int kept = 0;
            for (int i = 0; i < _count; i++)
            {
                if (_ids.Contains(_orders[i].Id))
                {
                    _orders[kept++] = _orders[i];
                }
            }

            _count = kept;
        }
    }
}
