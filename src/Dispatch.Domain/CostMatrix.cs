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

    /// <summary>How much each second of delay counts when deciding who is left out.</summary>
    /// <remarks>
    /// The waiting cost already grows one second per second once food is ready, which makes a late
    /// order look expensive. A weight of 1 would only cancel that; 2 makes it gain priority.
    /// </remarks>
    private const int DelayWeight = 2;

    /// <summary>
    /// Makes the most delayed orders the cheapest to serve. The amount is the same across a whole
    /// row, so it changes which orders are left out when couriers are scarce, and never changes
    /// the choice when every order is served.
    /// </summary>
    public static void AddDelayPriority(Span<int> cost, ReadOnlySpan<int> foodReadySeconds, int couriers)
    {
        EnsureShape(cost.Length, foodReadySeconds.Length, couriers);
        int mostDelayed = int.MaxValue;
        foreach (int foodReady in foodReadySeconds)
        {
            mostDelayed = Math.Min(mostDelayed, foodReady);
        }

        for (int order = 0; order < foodReadySeconds.Length; order++)
        {
            long handicap = DelayWeight * ((long)foodReadySeconds[order] - mostDelayed);
            foreach (ref int cell in cost.Slice(order * couriers, couriers))
            {
                if (cell != Infeasible)
                {
                    cell = (int)Math.Min(cell + handicap, Infeasible - 1);
                }
            }
        }
    }

    internal static void EnsureShape(int cells, int orders, int couriers)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(couriers);
        ArgumentOutOfRangeException.ThrowIfNotEqual((long)cells, (long)orders * couriers, nameof(cells));
    }
}
