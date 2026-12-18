namespace Dispatch.Adapters.Api;

public sealed record ApiOptions
{
    /// <summary>Sustained requests per second from one address.</summary>
    public int RequestsPerSecond { get; init; } = 50;

    /// <summary>Requests one address can make at once after being quiet.</summary>
    public int Burst { get; init; } = 100;

    /// <summary>Largest HTTP body. Enough for a comparison of 100 by 100.</summary>
    public long MaxBodyBytes { get; init; } = 256 * 1024;

    /// <summary>How far from now the food of a new order may be ready, in either direction.</summary>
    public TimeSpan MaxReadyDistance { get; init; } = TimeSpan.FromDays(1);
}
