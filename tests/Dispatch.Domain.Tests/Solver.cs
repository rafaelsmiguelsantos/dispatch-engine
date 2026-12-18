using Dispatch.Domain;

namespace Dispatch.Domain.Tests;

/// <summary>Allocating wrappers that keep the tests readable.</summary>
internal static class Solver
{
    public static int[] Greedy(int[] travel, int orders, int couriers)
    {
        int[] result = new int[orders];
        GreedyMatcher.Solve(travel, couriers, result, new int[couriers]);
        return result;
    }

    public static int[] Hungarian(int[] cost, int orders, int couriers)
    {
        int[] result = new int[orders];
        long[] longs = new long[HungarianMatcher.LongScratchLength(orders, couriers)];
        int[] ints = new int[HungarianMatcher.IntScratchLength(orders, couriers)];

        // Pooled buffers arrive dirty; the tests must not hide a missing Clear.
        Array.Fill(longs, 0x5A5A5A5A);
        Array.Fill(ints, 0x5A5A5A5A);
        HungarianMatcher.Solve(cost, couriers, result, longs, ints);
        return result;
    }

    public static int[] Cost(int[] travel, int[] foodReady, int couriers)
    {
        int[] cost = new int[travel.Length];
        CostMatrix.Fill(travel, foodReady, couriers, cost);
        return cost;
    }
}
