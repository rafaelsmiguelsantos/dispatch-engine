namespace Dispatch.Domain;

/// <summary>An assignment is a span with one entry per order: the courier index, or <see cref="None"/>.</summary>
public static class Assignment
{
    /// <summary>The order got no courier in this round.</summary>
    public const int None = -1;

    /// <summary>Adds up both indicators. Courier wait is reported, never optimized.</summary>
    public static AssignmentSummary Summarize(
        ReadOnlySpan<int> courierByOrder,
        ReadOnlySpan<int> travelSeconds,
        ReadOnlySpan<int> foodReadySeconds,
        int couriers)
    {
        CostMatrix.EnsureShape(travelSeconds.Length, foodReadySeconds.Length, couriers);
        ArgumentOutOfRangeException.ThrowIfNotEqual(courierByOrder.Length, foodReadySeconds.Length);

        int assigned = 0;
        long foodWait = 0;
        long courierWait = 0;

        for (int order = 0; order < courierByOrder.Length; order++)
        {
            int courier = courierByOrder[order];
            if (courier == None)
            {
                continue;
            }

            Pickup pickup = Pickup.At(travelSeconds[(order * couriers) + courier], foodReadySeconds[order]);
            assigned++;
            foodWait += pickup.FoodWaitSeconds;
            courierWait += pickup.CourierWaitSeconds;
        }

        return new AssignmentSummary(assigned, courierByOrder.Length - assigned, foodWait, courierWait);
    }
}

/// <summary>Totals of one round.</summary>
public readonly record struct AssignmentSummary(
    int AssignedOrders,
    int UnassignedOrders,
    long FoodWaitSeconds,
    long CourierWaitSeconds);
