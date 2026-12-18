using BenchmarkDotNet.Attributes;
using Dispatch.Domain;

namespace Dispatch.Benchmarks;

/// <summary>Greedy against Hungarian on a synthetic round. Cost matrix construction is included in matching.</summary>
[MemoryDiagnoser]
public class MatchingBenchmarks
{
    private int[] _travel = [];
    private int[] _foodReady = [];
    private int[] _allFoodReady = [];
    private int[] _cost = [];
    private int[] _assignment = [];
    private int[] _intScratch = [];
    private long[] _longScratch = [];

    [Params(100, 1000)]
    public int Size { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        // Couriers and stores on a 12 x 12 km plane, riding in a straight line at 24 km/h.
        var random = new Random(42);
        (double X, double Y)[] stores = Points(random);
        (double X, double Y)[] couriers = Points(random);
        _travel = [.. stores.SelectMany(store => couriers.Select(courier => TravelSeconds(store, courier)))];
        _foodReady = [.. Enumerable.Range(0, Size).Select(_ => random.Next(-300, 1200))];
        _allFoodReady = new int[Size];
        _cost = new int[Size * Size];
        _assignment = new int[Size];
        _intScratch = new int[HungarianMatcher.IntScratchLength(Size, Size)];
        _longScratch = new long[HungarianMatcher.LongScratchLength(Size, Size)];
    }

    [Benchmark(Baseline = true)]
    public int Greedy()
    {
        GreedyMatcher.Solve(_travel, Size, _assignment, _intScratch);
        return _assignment[0];
    }

    [Benchmark]
    public int Hungarian() => Match(_foodReady);

    /// <summary>Hard case: every order is ready, so almost no pair costs zero and searches get longer.</summary>
    [Benchmark]
    public int HungarianAllFoodReady() => Match(_allFoodReady);

    private int Match(int[] foodReady)
    {
        CostMatrix.Fill(_travel, foodReady, Size, _cost);
        HungarianMatcher.Solve(_cost, Size, _assignment, _longScratch, _intScratch);
        return _assignment[0];
    }

    private (double X, double Y)[] Points(Random random) =>
        [.. Enumerable.Range(0, Size).Select(_ => (random.NextDouble() * 12_000, random.NextDouble() * 12_000))];

    private static int TravelSeconds((double X, double Y) a, (double X, double Y) b)
    {
        const double MetersPerSecond = 24_000 / 3600.0;
        return (int)(Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) / MetersPerSecond);
    }
}
