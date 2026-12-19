namespace Dispatch.Adapters.TravelTime;

/// <summary>
/// Travel seconds by pair of cells, bounded in size and age. It keeps two generations: when the current
/// one fills up or gets old, it becomes the previous one and that one is emptied and reused. No entry
/// needs a date of its own, and nothing is allocated once both have grown.
/// </summary>
internal sealed class PairCache(int capacity, TimeSpan lifetime, TimeProvider clock)
{
    private readonly int _generationCapacity = Math.Max(1, capacity / 2);
    private readonly TimeSpan _generationLifetime = lifetime / 2;
    private Dictionary<(ulong From, ulong To), int> _current = [];
    private Dictionary<(ulong From, ulong To), int> _previous = [];
    private long _startedAt = clock.GetTimestamp();

    public int Count => _current.Count + _previous.Count;

    /// <summary>Call it before a series of lookups.</summary>
    public void DropOld()
    {
        TimeSpan age = clock.GetElapsedTime(_startedAt);
        if (age >= _generationLifetime)
        {
            Turn();
            if (age >= lifetime)
            {
                Turn(); // nobody asked for so long that both are old
            }
        }
    }

    public bool TryGet(ulong from, ulong to, out int seconds) =>
        _current.TryGetValue((from, to), out seconds) || _previous.TryGetValue((from, to), out seconds);

    public void Set(ulong from, ulong to, int seconds)
    {
        if (_current.Count >= _generationCapacity)
        {
            Turn();
        }

        _current[(from, to)] = seconds;
    }

    private void Turn()
    {
        (_current, _previous) = (_previous, _current);
        _current.Clear();
        _startedAt = clock.GetTimestamp();
    }
}
