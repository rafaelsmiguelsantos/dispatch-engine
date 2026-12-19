namespace Dispatch.Application;

public sealed record RoundOptions
{
    /// <summary>Time between rounds. Longer rounds see more pairs at once; shorter ones answer sooner.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Wait before the first round. After a restart the index is empty, and deciding with the first
    /// couriers to reconnect would give them every order in the city.
    /// </summary>
    public TimeSpan WarmUp { get; init; }

    /// <summary>How long a round may wait for travel times before giving up.</summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromMilliseconds(800);

    /// <summary>An order enters the rounds only when its food is this close to ready.</summary>
    public TimeSpan HoldUntilReadyIn { get; init; } = TimeSpan.FromMinutes(8);

    public DispatchPolicy Policy { get; init; } = DispatchPolicy.Matching;

    /// <summary>Upper bound of rows. Caps both memory and the time spent in the matcher.</summary>
    public int MaxOrders { get; init; } = 500;

    /// <summary>Upper bound of columns.</summary>
    public int MaxCouriers { get; init; } = 1000;

    /// <summary>Most refusals remembered at once.</summary>
    public int MaxBlockedPairs { get; init; } = 2000;
}
