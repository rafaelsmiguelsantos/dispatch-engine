using System.Buffers;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Adapters.TravelTime;

/// <summary>
/// Travel times over real streets, from an OSRM server: one-way streets, rivers and bridges included.
/// Every round starts from the straight line and replaces what the routes know better, so a slow or
/// missing server makes the decision worse but never stops it.
/// </summary>
/// <remarks>
/// When all the pairs are in the cache the call is synchronous and allocates nothing. One round at a
/// time: it is not meant for concurrent calls.
/// </remarks>
/// <param name="http">A client whose base address is the server. Asked for at each use, so a factory can renew it.</param>
/// <param name="estimates">What to answer when there is no route.</param>
/// <param name="listener">Hears how many pairs were estimated, and why.</param>
/// <param name="clock">Measures the age of the cache, the timeout and the pause.</param>
/// <param name="options">Limits.</param>
public sealed class OsrmTravelTimeProvider(
    Func<HttpClient> http,
    StraightLineTravelTimeProvider estimates,
    ITravelTimeListener listener,
    TimeProvider clock,
    RoutingOptions options) : ITravelTimeProvider
{
    /// <summary>The server has no useful answer for this pair. Remembered too, or it would be asked every round.</summary>
    private const int OffTheMap = -1;

    private const int NotAnswered = -2;

    private readonly PairCache _cache = new(options.CacheCapacity, options.CacheLifetime, clock);
    private int _failures;
    private long? _pausedAt;

    /// <summary>Pairs remembered. Never above the capacity.</summary>
    public int Cached => _cache.Count;

    public ValueTask FillTravelSecondsAsync(
        ReadOnlyMemory<GeoPoint> couriers,
        ReadOnlyMemory<GeoPoint> stores,
        Memory<int> travelSeconds,
        CancellationToken cancellationToken)
    {
        estimates.Fill(couriers.Span, stores.Span, travelSeconds.Span, cancellationToken);
        _cache.DropOld();
        (int routed, int unknown) = UseCache(couriers.Span, stores.Span, travelSeconds.Span);
        if (unknown > 0 && !IsPaused())
        {
            return new ValueTask(AskAsync(couriers, stores, travelSeconds, cancellationToken));
        }

        listener.Answered(routed, travelSeconds.Length - routed);
        return ValueTask.CompletedTask;
    }

    private (int Routed, int Unknown) UseCache(ReadOnlySpan<GeoPoint> couriers, ReadOnlySpan<GeoPoint> stores, Span<int> cells)
    {
        int routed = 0;
        int unknown = 0;
        ulong[] from = ArrayPool<ulong>.Shared.Rent(couriers.Length);
        try
        {
            for (int courier = 0; courier < couriers.Length; courier++)
            {
                from[courier] = CellOf(couriers[courier]);
            }

            int cell = 0;
            foreach (GeoPoint store in stores)
            {
                ulong to = CellOf(store);
                for (int courier = 0; courier < couriers.Length; courier++, cell++)
                {
                    if (!_cache.TryGet(from[courier], to, out int seconds))
                    {
                        unknown++;
                    }
                    else if (seconds != OffTheMap)
                    {
                        cells[cell] = seconds;
                        routed++;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(from);
        }

        return (routed, unknown);
    }

    private async Task AskAsync(
        ReadOnlyMemory<GeoPoint> couriers, ReadOnlyMemory<GeoPoint> stores, Memory<int> cells, CancellationToken cancellationToken)
    {
        // Several couriers wait at the same corner and one store has many orders: each place goes once.
        (ulong[] origins, ulong[] destinations) = FindUnknown(couriers.Span, stores.Span);
        int length = origins.Length * destinations.Length;
        int[] answers = ArrayPool<int>.Shared.Rent(length);
        try
        {
            answers.AsSpan(0, length).Fill(NotAnswered);
            await RequestAllAsync(origins, destinations, answers, cancellationToken).ConfigureAwait(false);
            int routed = UseAnswers(couriers.Span, stores.Span, origins, destinations, answers, cells.Span);
            listener.Answered(routed, cells.Length - routed);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(answers);
        }
    }

    private (ulong[] Origins, ulong[] Destinations) FindUnknown(ReadOnlySpan<GeoPoint> couriers, ReadOnlySpan<GeoPoint> stores)
    {
        HashSet<ulong> from = [];
        foreach (GeoPoint courier in couriers)
        {
            from.Add(CellOf(courier));
        }

        HashSet<ulong> origins = [];
        HashSet<ulong> destinations = [];
        HashSet<ulong> seen = [];
        foreach (GeoPoint store in stores)
        {
            ulong to = CellOf(store);
            if (!seen.Add(to))
            {
                continue;
            }

            foreach (ulong origin in from)
            {
                if (!_cache.TryGet(origin, to, out _))
                {
                    origins.Add(origin);
                    destinations.Add(to);
                }
            }
        }

        return ([.. origins], [.. destinations]);
    }

    /// <summary>Returns only when no request is left running: the buffer goes back to the pool right after.</summary>
    private async Task RequestAllAsync(ulong[] origins, ulong[] destinations, int[] answers, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(options.Timeout, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        IEnumerable<(int Origin, int Destination)> blocks =
            from destination in Enumerable.Range(0, (destinations.Length + options.MaxLocations - 1) / options.MaxLocations)
            from origin in Enumerable.Range(0, (origins.Length + options.MaxLocations - 1) / options.MaxLocations)
            select (origin * options.MaxLocations, destination * options.MaxLocations);
        try
        {
            await Parallel.ForEachAsync(
                blocks,
                new ParallelOptions { MaxDegreeOfParallelism = options.ParallelRequests, CancellationToken = stop.Token },
                async (block, token) => await RequestAsync(origins, destinations, block, answers, token).ConfigureAwait(false))
                .ConfigureAwait(false);
            _failures = 0;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Whatever arrived before the failure is still used.
            if (++_failures >= options.FailuresBeforePause)
            {
                _failures = options.FailuresBeforePause - 1; // after the pause, one more failure is enough
                _pausedAt = clock.GetTimestamp();
            }

            listener.RoutingFailed(timeout.IsCancellationRequested
                ? new TimeoutException($"The routing service took more than {options.Timeout.TotalMilliseconds} ms.", exception)
                : exception);
        }
    }

    private async Task RequestAsync(
        ulong[] origins, ulong[] destinations, (int Origin, int Destination) block, int[] answers, CancellationToken cancellationToken)
    {
        int from = Math.Min(options.MaxLocations, origins.Length - block.Origin);
        int to = Math.Min(options.MaxLocations, destinations.Length - block.Destination);
        string url = BuildUrl(origins.AsSpan(block.Origin, from), destinations.AsSpan(block.Destination, to));

        Table? table = await http().GetFromJsonAsync<Table>(new Uri(url, UriKind.Relative), cancellationToken).ConfigureAwait(false);
        if (table?.Durations?.Length != from || table.Sources?.Length != from || table.Destinations?.Length != to)
        {
            throw new InvalidDataException("The routing service answered something else.");
        }

        for (int origin = 0; origin < from; origin++)
        {
            double?[] row = table.Durations[origin];
            for (int destination = 0; destination < to; destination++)
            {
                bool onTheMap = table.Sources[origin].Distance <= options.MaxMetersToStreet
                    && table.Destinations[destination].Distance <= options.MaxMetersToStreet;
                answers[((block.Destination + destination) * origins.Length) + block.Origin + origin] =
                    !onTheMap ? OffTheMap
                    : row[destination] is { } seconds ? TravelSeconds.From(seconds)
                    : CostMatrix.Infeasible; // two places with no way between them
            }
        }
    }

    private string BuildUrl(ReadOnlySpan<ulong> origins, ReadOnlySpan<ulong> destinations)
    {
        var url = new StringBuilder("table/v1/driving/");
        foreach (ulong origin in origins)
        {
            AppendCenter(url, origin).Append(';');
        }

        foreach (ulong destination in destinations)
        {
            AppendCenter(url, destination).Append(';');
        }

        url.Length--;
        url.Append("?annotations=duration&sources=").AppendJoin(';', Enumerable.Range(0, origins.Length));
        url.Append("&destinations=").AppendJoin(';', Enumerable.Range(origins.Length, destinations.Length));
        return url.ToString();
    }

    /// <summary>Returns how many pairs have a routed time.</summary>
    private int UseAnswers(
        ReadOnlySpan<GeoPoint> couriers,
        ReadOnlySpan<GeoPoint> stores,
        ulong[] origins,
        ulong[] destinations,
        int[] answers,
        Span<int> cells)
    {
        Dictionary<ulong, int> columnOf = IndexOf(origins);
        Dictionary<ulong, int> rowOf = IndexOf(destinations);
        int routed = 0;
        int cell = 0;
        foreach (GeoPoint store in stores)
        {
            ulong to = CellOf(store);
            int row = rowOf.GetValueOrDefault(to, -1);
            foreach (GeoPoint courier in couriers)
            {
                ulong from = CellOf(courier);
                int answer = row >= 0 && columnOf.TryGetValue(from, out int column)
                    ? answers[(row * origins.Length) + column]
                    : NotAnswered;
                if (answer == NotAnswered && _cache.TryGet(from, to, out int known))
                {
                    answer = known;
                }

                if (answer >= 0)
                {
                    cells[cell] = answer;
                    routed++;
                }

                cell++;
            }
        }

        // Only now: a full cache makes room by forgetting, and the loop above still needed it.
        for (int i = 0; i < origins.Length * destinations.Length; i++)
        {
            if (answers[i] != NotAnswered)
            {
                _cache.Set(origins[i % origins.Length], destinations[i / origins.Length], answers[i]);
            }
        }

        return routed;
    }

    private bool IsPaused()
    {
        if (_pausedAt is { } since && clock.GetElapsedTime(since) >= options.Pause)
        {
            _pausedAt = null;
        }

        return _pausedAt is not null;
    }

    private static Dictionary<ulong, int> IndexOf(ulong[] places)
    {
        var index = new Dictionary<ulong, int>(places.Length);
        for (int i = 0; i < places.Length; i++)
        {
            index.Add(places[i], i);
        }

        return index;
    }

    private ulong CellOf(GeoPoint point) =>
        ((ulong)(uint)(int)Math.Floor(point.Latitude / options.CellDegrees) << 32)
        | (uint)(int)Math.Floor(point.Longitude / options.CellDegrees);

    private StringBuilder AppendCenter(StringBuilder url, ulong cell)
    {
        double latitude = ((int)(cell >> 32) + 0.5) * options.CellDegrees;
        double longitude = ((int)(uint)cell + 0.5) * options.CellDegrees;
        return url.Append(CultureInfo.InvariantCulture, $"{longitude:F6},{latitude:F6}");
    }

    private sealed record Table(double?[][]? Durations, Waypoint[]? Sources, Waypoint[]? Destinations);

    /// <param name="Distance">Meters between the point sent and the nearest street.</param>
    private sealed record Waypoint(double Distance);
}
