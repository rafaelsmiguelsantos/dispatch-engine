namespace Dispatch.Adapters.TravelTime;

public sealed record RoutingOptions
{
    /// <summary>
    /// How long a round waits for routes. It has to be well below the budget of the round, so that there
    /// is time left to decide with estimates.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Side of the square, in degrees, where every point counts as the same place. 0.001 is about 110 m.</summary>
    public double CellDegrees { get; init; } = 0.001;

    /// <summary>Longest time an answer is reused. Shorter follows traffic better, if the service knows about it.</summary>
    public TimeSpan CacheLifetime { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Most pairs remembered.</summary>
    public int CacheCapacity { get; init; } = 500_000;

    /// <summary>Most origins, and most destinations, in one request. The default of osrm-routed allows 100 by 100.</summary>
    public int MaxLocations { get; init; } = 100;

    public int ParallelRequests { get; init; } = 4;

    /// <summary>A point farther than this from any street is off the map, and the answer about it is worthless.</summary>
    public double MaxMetersToStreet { get; init; } = 500;

    /// <summary>After this many failures in a row, the rounds stop asking for a while.</summary>
    public int FailuresBeforePause { get; init; } = 3;

    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(10);
}
