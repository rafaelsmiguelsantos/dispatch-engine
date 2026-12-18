namespace Dispatch.Domain;

/// <summary>Baseline: one order at a time, in arrival order, to the nearest free courier.</summary>
public static class GreedyMatcher
{
    /// <param name="travelSeconds">Travel times. Greedy looks at distance, not at waiting cost.</param>
    /// <param name="couriers">Number of columns.</param>
    /// <param name="courierByOrder">Output, one entry per order.</param>
    /// <param name="busy">Scratch, one entry per courier. Needs no clearing by the caller.</param>
    public static void Solve(
        ReadOnlySpan<int> travelSeconds,
        int couriers,
        Span<int> courierByOrder,
        Span<int> busy)
    {
        CostMatrix.EnsureShape(travelSeconds.Length, courierByOrder.Length, couriers);
        busy = busy[..couriers];
        busy.Clear();

        for (int order = 0; order < courierByOrder.Length; order++)
        {
            ReadOnlySpan<int> row = travelSeconds.Slice(order * couriers, couriers);
            int nearest = Assignment.None;
            int nearestTravel = CostMatrix.Infeasible;

            for (int courier = 0; courier < row.Length; courier++)
            {
                // Strict comparison: ties go to the lowest index and Infeasible never wins.
                if (busy[courier] == 0 && row[courier] < nearestTravel)
                {
                    nearest = courier;
                    nearestTravel = row[courier];
                }
            }

            courierByOrder[order] = nearest;
            if (nearest != Assignment.None)
            {
                busy[nearest] = 1;
            }
        }
    }
}
