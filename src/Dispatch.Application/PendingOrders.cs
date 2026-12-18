using Dispatch.Domain;

namespace Dispatch.Application;

public enum AddOrderResult
{
    Added,
    Duplicate,
    Full,
}

/// <summary>
/// Orders nobody has accepted yet, in arrival order. An order on hold (offered to someone) keeps its
/// place but stays out of the rounds. Thread-safe and bounded.
/// </summary>
public sealed class PendingOrders
{
    private readonly Lock _gate = new();
    private readonly Order[] _orders;
    private readonly Dictionary<OrderId, DateTimeOffset> _heldUntil;
    private int _count;

    public PendingOrders(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _orders = new Order[capacity];
        _heldUntil = new Dictionary<OrderId, DateTimeOffset>(capacity);
    }

    /// <summary>Includes the orders on hold.</summary>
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

    public AddOrderResult TryAdd(in Order order, DateTimeOffset heldUntil = default)
    {
        if (!order.Store.IsValid)
        {
            throw new ArgumentException("The store position is not a valid coordinate.", nameof(order));
        }

        lock (_gate)
        {
            if (_heldUntil.ContainsKey(order.Id))
            {
                return AddOrderResult.Duplicate;
            }

            if (_count == _orders.Length)
            {
                return AddOrderResult.Full;
            }

            _heldUntil.Add(order.Id, heldUntil);
            _orders[_count++] = order;
            return AddOrderResult.Added;
        }
    }

    /// <summary>
    /// Copies the orders ready by <paramref name="readyBy"/> and not on hold, in arrival order,
    /// until the destination is full. Returns how many were copied.
    /// </summary>
    public int CopyDue(
        DateTimeOffset now,
        DateTimeOffset readyBy,
        Span<OrderId> ids,
        Span<GeoPoint> stores,
        Span<DateTimeOffset> foodReadyAt)
    {
        lock (_gate)
        {
            int copied = 0;
            for (int i = 0; i < _count && copied < ids.Length; i++)
            {
                ref readonly Order order = ref _orders[i];
                if (order.FoodReadyAt <= readyBy && _heldUntil[order.Id] <= now)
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

    /// <summary>Keeps an order out of the rounds until the given time. Ignored if unknown.</summary>
    public void Hold(OrderId id, DateTimeOffset until)
    {
        lock (_gate)
        {
            if (_heldUntil.ContainsKey(id))
            {
                _heldUntil[id] = until;
            }
        }
    }

    /// <summary>Brings an order back to the rounds, in its original place. Ignored if unknown.</summary>
    public void Release(OrderId id) => Hold(id, default);

    public void Remove(OrderId id)
    {
        lock (_gate)
        {
            if (!_heldUntil.Remove(id))
            {
                return;
            }

            int index = 0;
            while (_orders[index].Id != id)
            {
                index++;
            }

            _count--;
            Array.Copy(_orders, index + 1, _orders, index, _count - index);
        }
    }
}
