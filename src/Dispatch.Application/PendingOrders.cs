using Dispatch.Domain;

namespace Dispatch.Application;

public enum AddOrderResult
{
    Added,

    /// <summary>The same order is already known. Nothing changed.</summary>
    Duplicate,

    /// <summary>The id belongs to an order with other data.</summary>
    Conflict,

    /// <summary>The same order was cancelled before. It stays cancelled.</summary>
    Cancelled,

    /// <summary>The same id is being saved right now, and that may still fail. Try again shortly.</summary>
    InProgress,

    Full,
}

/// <summary>
/// Orders nobody has accepted yet, in arrival order. An order on hold (offered to someone) keeps its
/// place but stays out of the rounds. Thread-safe and bounded.
/// </summary>
public sealed class PendingOrders
{
    /// <summary>Hold of an order that is not saved yet.</summary>
    public static readonly DateTimeOffset Unsaved = DateTimeOffset.MaxValue;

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
            if (_heldUntil.TryGetValue(order.Id, out DateTimeOffset knownHold))
            {
                return knownHold == Unsaved ? AddOrderResult.InProgress
                    : _orders[IndexOf(order.Id)] == order ? AddOrderResult.Duplicate
                    : AddOrderResult.Conflict;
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

            int index = IndexOf(id);
            _count--;
            Array.Copy(_orders, index + 1, _orders, index, _count - index);
            _orders[_count] = default; // or the last slot would keep the owner's name alive
        }
    }

    /// <summary>Only for ids known to be present.</summary>
    private int IndexOf(OrderId id)
    {
        int index = 0;
        while (_orders[index].Id != id)
        {
            index++;
        }

        return index;
    }
}
