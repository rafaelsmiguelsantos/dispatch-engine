using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Adapters.Telemetry;

/// <summary>
/// Counts what became of each position. Without it, a wrong clock on either side looks like a city
/// with no couriers: every reading is discarded and nothing says why.
/// </summary>
internal sealed class MeteredPositionStore : IPositionStore
{
    private readonly IPositionStore _inner;
    private readonly Counter<long> _positions;

    [SuppressMessage("Reliability", "CA2000", Justification = "The factory owns the meter and disposes it.")]
    public MeteredPositionStore(IPositionStore inner, IMeterFactory factory)
    {
        _inner = inner;
        _positions = factory.Create(EngineMetrics.MeterName).CreateCounter<long>(
            "dispatch.positions", "{position}", "Positions received, by what became of them.");
    }

    public int Count => _inner.Count;

    public PositionResult Apply(in PositionUpdate update)
    {
        PositionResult result = _inner.Apply(update);
        _positions.Add(1, new KeyValuePair<string, object?>("result", ResultName(result))); // one tag does not allocate
        return result;
    }

    public int RemoveExpired() => _inner.RemoveExpired();

    public int CopyCandidates(ReadOnlySpan<GeoPoint> stores, Span<CourierId> couriers, Span<GeoPoint> positions) =>
        _inner.CopyCandidates(stores, couriers, positions);

    public void Reserve(CourierId courier, DateTimeOffset until) => _inner.Reserve(courier, until);

    public void Release(CourierId courier) => _inner.Release(courier);

    private static string ResultName(PositionResult result) => result switch
    {
        PositionResult.Accepted => "accepted",
        PositionResult.OutsideValidity => "outside_validity",
        PositionResult.Full => "full",
        PositionResult.Stale => "stale",
        PositionResult.Invalid => "invalid",
        _ => "unknown",
    };
}
