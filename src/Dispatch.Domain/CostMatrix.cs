namespace Dispatch.Domain;

/// <summary>
/// Matrices are flat, row-major buffers: one row per order, one column per courier.
/// Costs are whole seconds, not floating point: sums are exact and results are reproducible.
/// </summary>
public static class CostMatrix
{
    /// <summary>The "infinite" value: this courier cannot serve this order.</summary>
    public const int Infeasible = int.MaxValue;

    /// <summary>Turns travel times into costs: the seconds that ready food waits for pickup.</summary>
    public static void Fill(
        ReadOnlySpan<int> travelSeconds,
        ReadOnlySpan<int> foodReadySeconds,
        int couriers,
        Span<int> cost)
    {
        EnsureShape(travelSeconds.Length, foodReadySeconds.Length, couriers);
        ArgumentOutOfRangeException.ThrowIfNotEqual(cost.Length, travelSeconds.Length);

        for (int order = 0; order < foodReadySeconds.Length; order++)
        {
            int foodReady = foodReadySeconds[order];
            ReadOnlySpan<int> travelRow = travelSeconds.Slice(order * couriers, couriers);
            Span<int> costRow = cost.Slice(order * couriers, couriers);

            for (int courier = 0; courier < travelRow.Length; courier++)
            {
                int travel = travelRow[courier];
                ArgumentOutOfRangeException.ThrowIfNegative(travel, nameof(travelSeconds));

                // A huge but reachable wait must not be confused with the Infeasible marker.
                costRow[courier] = travel == Infeasible
                    ? Infeasible
                    : (int)Math.Min(Pickup.At(travel, foodReady).FoodWaitSeconds, Infeasible - 1);
            }
        }
    }

    internal static void EnsureShape(int cells, int orders, int couriers)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(couriers);
        ArgumentOutOfRangeException.ThrowIfNotEqual((long)cells, (long)orders * couriers, nameof(cells));
    }
}
