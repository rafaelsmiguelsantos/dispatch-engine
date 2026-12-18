using Dispatch.Application;
using Dispatch.Domain;
using H3;
using H3.Algorithms;
using H3.Model;

namespace Dispatch.Adapters.InMemory;

/// <summary>
/// Spatial index over H3 cells. Each courier occupies one slot across parallel arrays, and the
/// couriers of a cell form a linked list of slot numbers. Moving a courier touches a few integers,
/// and its memory is fixed at construction.
/// </summary>
/// <remarks>
/// One lock guards everything. Reads copy out under it, so a round gets a consistent snapshot and
/// then works without holding anything.
/// </remarks>
public sealed class H3PositionStore : IPositionStore
{
    private const int NoSlot = -1;
    private const int MaxCachedDisks = 4096;
    private const double RadiansPerDegree = Math.PI / 180;

    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly PositionStoreOptions _options;

    private readonly Dictionary<CourierId, int> _slotByCourier;
    private readonly Dictionary<ulong, int> _firstSlotByCell;
    private readonly Dictionary<GeoPoint, ulong[]> _diskByStore = [];

    // By courier, not by slot: the reservation must survive when the position expires.
    private readonly Dictionary<CourierId, DateTimeOffset> _reservedUntil = [];

    // Slots 0.._count-1 are in use. Removal moves the last slot into the hole, so scans stay dense.
    private readonly CourierId[] _courier;
    private readonly long[] _session;
    private readonly long[] _sequence;
    private readonly GeoPoint[] _position;
    private readonly DateTimeOffset[] _measuredAt;
    private readonly ulong[] _cell;
    private readonly int[] _next;
    private readonly int[] _previous;
    private readonly int[] _lastQuery;
    private int _count;
    private int _query;

    public H3PositionStore(TimeProvider clock, PositionStoreOptions options)
    {
        int capacity = options.Capacity;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity, nameof(options));
        _clock = clock;
        _options = options;
        _slotByCourier = new Dictionary<CourierId, int>(capacity);
        _firstSlotByCell = new Dictionary<ulong, int>(capacity);
        _courier = new CourierId[capacity];
        _session = new long[capacity];
        _sequence = new long[capacity];
        _position = new GeoPoint[capacity];
        _measuredAt = new DateTimeOffset[capacity];
        _cell = new ulong[capacity];
        _next = new int[capacity];
        _previous = new int[capacity];
        _lastQuery = new int[capacity];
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

    /// <summary>Cells holding at least one courier. Goes back to zero when everybody leaves.</summary>
    public int OccupiedCells
    {
        get
        {
            lock (_gate)
            {
                return _firstSlotByCell.Count;
            }
        }
    }

    public PositionResult Apply(in PositionUpdate update)
    {
        if (!update.Position.IsValid)
        {
            return PositionResult.Invalid;
        }

        DateTimeOffset now = _clock.GetUtcNow();
        if (update.MeasuredAt < now - _options.Validity || update.MeasuredAt > now + _options.ClockTolerance)
        {
            return PositionResult.OutsideValidity;
        }

        ulong cell = CellOf(update.Position); // the expensive part, outside the lock
        lock (_gate)
        {
            if (_slotByCourier.TryGetValue(update.Courier, out int slot))
            {
                if (!update.Supersedes(_session[slot], _sequence[slot], _measuredAt[slot]))
                {
                    return PositionResult.Stale;
                }

                if (_cell[slot] != cell)
                {
                    Unlink(slot);
                    Link(slot, cell);
                }
            }
            else
            {
                if (_count == _courier.Length)
                {
                    return PositionResult.Full;
                }

                slot = _count++;
                _slotByCourier.Add(update.Courier, slot);
                _courier[slot] = update.Courier;
                _lastQuery[slot] = 0;
                Link(slot, cell);
            }

            _session[slot] = update.Session;
            _sequence[slot] = update.Sequence;
            _position[slot] = update.Position;
            _measuredAt[slot] = update.MeasuredAt;
            return PositionResult.Accepted;
        }
    }

    public int RemoveExpired()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        DateTimeOffset oldest = now - _options.Validity;
        lock (_gate)
        {
            int before = _count;

            // Backwards: the slot moved into a hole was already checked.
            for (int slot = _count - 1; slot >= 0; slot--)
            {
                if (_measuredAt[slot] < oldest)
                {
                    Remove(slot);
                }
            }

            foreach ((CourierId courier, DateTimeOffset until) in _reservedUntil)
            {
                if (until <= now)
                {
                    _reservedUntil.Remove(courier); // allowed while enumerating a Dictionary
                }
            }

            return before - _count;
        }
    }

    public int CopyCandidates(ReadOnlySpan<GeoPoint> stores, Span<CourierId> couriers, Span<GeoPoint> positions)
    {
        int limit = Math.Min(couriers.Length, positions.Length);
        int copied = 0;
        lock (_gate)
        {
            // Stamping a slot with the query number removes duplicates without a set to clear.
            int query = NextQuery();

            // First an equal share for each store. Otherwise, when couriers outnumber the
            // destination, the first stores would fill it and the others would see nobody nearby.
            int share = stores.IsEmpty ? 0 : limit / stores.Length;
            foreach (GeoPoint store in stores)
            {
                int shareEnd = copied + share;
                for (int ring = 0; ring <= _options.Rings && copied < shareEnd; ring++)
                {
                    copied = CopyRing(store, ring, query, couriers, positions, copied, shareEnd);
                }
            }

            // Then whatever room is left, ring by ring, so the farthest are the ones left out.
            for (int ring = 0; ring <= _options.Rings && copied < limit; ring++)
            {
                foreach (GeoPoint store in stores)
                {
                    copied = CopyRing(store, ring, query, couriers, positions, copied, limit);
                }
            }
        }

        return copied;
    }

    public void Reserve(CourierId courier, DateTimeOffset until)
    {
        lock (_gate)
        {
            if (_reservedUntil.Count >= _options.Capacity && !_reservedUntil.ContainsKey(courier))
            {
                throw new InvalidOperationException("Too many reserved couriers.");
            }

            _reservedUntil[courier] = until;
        }
    }

    public void Release(CourierId courier)
    {
        lock (_gate)
        {
            _reservedUntil.Remove(courier);
        }
    }

    /// <summary>Appends the free couriers of one ring not yet copied by this query. Returns the new total.</summary>
    private int CopyRing(
        GeoPoint store, int ring, int query, Span<CourierId> couriers, Span<GeoPoint> positions, int copied, int limit)
    {
        foreach (ulong cell in Ring(DiskAround(store), ring))
        {
            int slot = _firstSlotByCell.GetValueOrDefault(cell, NoSlot);
            for (; slot != NoSlot && copied < limit; slot = _next[slot])
            {
                if (_lastQuery[slot] == query || _reservedUntil.ContainsKey(_courier[slot]))
                {
                    continue;
                }

                _lastQuery[slot] = query;
                couriers[copied] = _courier[slot];
                positions[copied] = _position[slot];
                copied++;
            }
        }

        return copied;
    }

    private int NextQuery()
    {
        if (_query == int.MaxValue)
        {
            Array.Clear(_lastQuery);
            _query = 0;
        }

        return ++_query;
    }

    private void Link(int slot, ulong cell)
    {
        int first = _firstSlotByCell.GetValueOrDefault(cell, NoSlot);
        _cell[slot] = cell;
        _previous[slot] = NoSlot;
        _next[slot] = first;
        if (first != NoSlot)
        {
            _previous[first] = slot;
        }

        _firstSlotByCell[cell] = slot;
    }

    private void Unlink(int slot)
    {
        int previous = _previous[slot];
        int next = _next[slot];
        if (next != NoSlot)
        {
            _previous[next] = previous;
        }

        if (previous != NoSlot)
        {
            _next[previous] = next;
        }
        else if (next != NoSlot)
        {
            _firstSlotByCell[_cell[slot]] = next;
        }
        else
        {
            _firstSlotByCell.Remove(_cell[slot]); // an empty cell must not stay behind
        }
    }

    private void Remove(int slot)
    {
        Unlink(slot);
        _slotByCourier.Remove(_courier[slot]);

        int last = --_count;
        if (slot == last)
        {
            return;
        }

        Unlink(last);
        _courier[slot] = _courier[last];
        _session[slot] = _session[last];
        _sequence[slot] = _sequence[last];
        _position[slot] = _position[last];
        _measuredAt[slot] = _measuredAt[last];
        _lastQuery[slot] = _lastQuery[last];
        _slotByCourier[_courier[slot]] = slot;
        Link(slot, _cell[last]);
    }

    private ulong CellOf(GeoPoint point) => H3Index.FromLatLng(
        new LatLng(point.Latitude * RadiansPerDegree, point.Longitude * RadiansPerDegree), _options.Resolution);

    /// <summary>Stores repeat round after round, so their neighborhoods are cached, with a ceiling.</summary>
    private ulong[] DiskAround(GeoPoint store)
    {
        if (!_diskByStore.TryGetValue(store, out ulong[]? disk))
        {
            if (_diskByStore.Count == MaxCachedDisks)
            {
                _diskByStore.Clear();
            }

            disk = [.. new H3Index(CellOf(store))
                .GridDiskDistances(_options.Rings)
                .OrderBy(neighbor => neighbor.Distance)
                .Select(neighbor => (ulong)neighbor.Index)];
            _diskByStore.Add(store, disk);
        }

        return disk;
    }

    /// <summary>
    /// Ring r starts after the 1 + 3r(r-1) cells of the inner rings. Near one of the 12 pentagons of
    /// the grid the disk is shorter; then the split shifts slightly but no cell is lost or repeated.
    /// </summary>
    private static ReadOnlySpan<ulong> Ring(ulong[] disk, int ring)
    {
        int start = ring == 0 ? 0 : 1 + (3 * ring * (ring - 1));
        int end = 1 + (3 * ring * (ring + 1));
        return disk.AsSpan()[Math.Min(start, disk.Length)..Math.Min(end, disk.Length)];
    }
}
