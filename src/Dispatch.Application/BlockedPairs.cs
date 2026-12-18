using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>
/// Pairs that must not be offered again for a while. Without it, the matching would choose the same
/// courier right after a refusal, forever. Thread-safe and bounded.
/// </summary>
public sealed class BlockedPairs
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly TimeSpan _duration;
    private readonly int _capacity;

    // Every entry lasts the same, so the queue is already in expiry order.
    private readonly Queue<Entry> _entries;

    public BlockedPairs(TimeProvider clock, TimeSpan duration, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        (_clock, _duration, _capacity) = (clock, duration, capacity);
        _entries = new Queue<Entry>(capacity);
    }

    /// <summary>When full, the oldest pair gives way: at worst a courier is asked again too soon.</summary>
    public void Add(OrderId order, CourierId courier)
    {
        DateTimeOffset until = _clock.GetUtcNow() + _duration;
        lock (_gate)
        {
            if (_entries.Count == _capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(new Entry(order, courier, until));
        }
    }

    /// <summary>
    /// Writes the position, in a matrix of orders by couriers, of each blocked pair present in it.
    /// Returns how many were written.
    /// </summary>
    public int CopyCells(ReadOnlySpan<OrderId> orders, ReadOnlySpan<CourierId> couriers, Span<int> cells)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        int copied = 0;
        lock (_gate)
        {
            while (_entries.TryPeek(out Entry oldest) && oldest.Until <= now)
            {
                _entries.Dequeue();
            }

            foreach (Entry entry in _entries)
            {
                int row = orders.IndexOf(entry.Order);
                int column = row < 0 ? -1 : couriers.IndexOf(entry.Courier);
                if (column >= 0 && copied < cells.Length)
                {
                    cells[copied++] = (row * couriers.Length) + column;
                }
            }
        }

        return copied;
    }

    private readonly record struct Entry(OrderId Order, CourierId Courier, DateTimeOffset Until);
}
