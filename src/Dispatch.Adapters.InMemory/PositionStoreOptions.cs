namespace Dispatch.Adapters.InMemory;

public sealed record PositionStoreOptions
{
    /// <summary>Most couriers held at once. Arrays are allocated at this size, once.</summary>
    public int Capacity { get; init; } = 10_000;

    /// <summary>A courier silent for longer than this leaves the index.</summary>
    public TimeSpan Validity { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How far in the future a reading may be dated, to tolerate phone clocks.</summary>
    public TimeSpan ClockTolerance { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>H3 resolution. At 8, neighboring cell centers are roughly 0.9 km apart.</summary>
    public int Resolution { get; init; } = 8;

    /// <summary>Rings of neighbor cells searched around the store's cell.</summary>
    public int Rings { get; init; } = 3;
}
