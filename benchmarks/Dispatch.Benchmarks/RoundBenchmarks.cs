using System.Buffers;
using BenchmarkDotNet.Attributes;
using Dispatch.Adapters.InMemory;
using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Benchmarks;

/// <summary>The steps of a full round at its default ceiling: 500 orders and 1,000 candidates out of 10,000 couriers.</summary>
[MemoryDiagnoser]
public class RoundBenchmarks
{
    private const int Orders = 500;
    private const int Candidates = 1000;
    private const int Refusals = 2000;

    private readonly StraightLineTravelTimeProvider _travelTimes = new();
    private readonly CourierId[] _courierIds = new CourierId[Candidates];
    private readonly GeoPoint[] _courierPositions = new GeoPoint[Candidates];
    private readonly int[] _travel = new int[Orders * Candidates];
    private readonly int[] _assignment = new int[Orders];
    private readonly OrderId[] _orderIds = [.. Enumerable.Range(0, Orders).Select(id => new OrderId(id))];
    private readonly int[] _cells = new int[Refusals];
    private H3PositionStore _positions = null!;
    private BlockedPairs _blocked = null!;
    private DispatchRound _round = null!;
    private RoundRequest _request;

    [GlobalSetup]
    public void Setup()
    {
        var clock = new FrozenClock();
        var random = new Random(42);
        _positions = new H3PositionStore(clock, new PositionStoreOptions());
        for (int id = 0; id < 10_000; id++)
        {
            _positions.Apply(new PositionUpdate(new CourierId(id), 1, 1, RandomPoint(random), clock.GetUtcNow()));
        }

        GeoPoint[] stores = [.. Enumerable.Range(0, Orders).Select(_ => RandomPoint(random))];
        DateTimeOffset[] foodReady = [.. stores.Select(_ => clock.GetUtcNow().AddSeconds(random.Next(-300, 480)))];
        _round = new DispatchRound(
            _travelTimes,
            clock,
            ArrayPool<int>.Create(DispatchRound.IntBufferLength(Orders, Candidates), 1),
            ArrayPool<long>.Create(HungarianMatcher.LongScratchLength(Orders, Candidates), 1));
        _request = new RoundRequest(stores, foodReady, _courierPositions);
        FindCandidates();

        _blocked = new BlockedPairs(clock, TimeSpan.FromMinutes(2), Refusals);
        for (int i = 0; i < Refusals; i++)
        {
            _blocked.Add(_orderIds[random.Next(Orders)], _courierIds[random.Next(Candidates)]);
        }
    }

    [Benchmark]
    public int FindCandidates() => _positions.CopyCandidates(_request.Stores.Span, _courierIds, _courierPositions);

    /// <summary>The list of refusals full, all of them about this round.</summary>
    [Benchmark]
    public int FindBlockedPairs() => _blocked.CopyCells(_orderIds, _courierIds, _cells);

    [Benchmark]
    public async ValueTask StraightLineTravelTimes() => await _travelTimes
        .FillTravelSecondsAsync(_courierPositions, _request.Stores, _travel, CancellationToken.None);

    [Benchmark]
    public async ValueTask<AssignmentSummary> TravelTimesPlusMatching() =>
        await _round.RunAsync(DispatchPolicy.Matching, _request, _assignment, CancellationToken.None);

    /// <summary>Half as many couriers as orders: the delay priority decides who is left out.</summary>
    [Benchmark]
    public async ValueTask<AssignmentSummary> ScarceCouriers() => await _round.RunAsync(
        DispatchPolicy.Matching, _request with { Couriers = _courierPositions.AsMemory(0, Orders / 2) }, _assignment, CancellationToken.None);

    // About 20 x 20 km.
    private static GeoPoint RandomPoint(Random random) =>
        new(-23.55 + ((random.NextDouble() - 0.5) * 0.18), -46.63 + ((random.NextDouble() - 0.5) * 0.2));

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
    }
}
