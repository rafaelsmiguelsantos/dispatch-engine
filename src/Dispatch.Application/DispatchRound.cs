using System.Buffers;
using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>Use case: decides one round. Fetches travel times first, then hands plain buffers to the domain.</summary>
public sealed class DispatchRound(
    ITravelTimeProvider travelTimes,
    TimeProvider clock,
    ArrayPool<int> intPool,
    ArrayPool<long> longPool)
{
    /// <param name="policy">How to choose the pairs.</param>
    /// <param name="request">Orders and couriers of this round.</param>
    /// <param name="courierByOrder">Output, one entry per order: courier index or <see cref="Assignment.None"/>.</param>
    /// <param name="cancellationToken">Cancels the round before the decision starts.</param>
    public async ValueTask<AssignmentSummary> RunAsync(
        DispatchPolicy policy,
        RoundRequest request,
        Memory<int> courierByOrder,
        CancellationToken cancellationToken)
    {
        int orders = request.Stores.Length;
        int couriers = request.Couriers.Length;
        ArgumentOutOfRangeException.ThrowIfNotEqual(request.FoodReadyAt.Length, orders, nameof(request));
        ArgumentOutOfRangeException.ThrowIfNotEqual(courierByOrder.Length, orders);

        DateTimeOffset now = clock.GetUtcNow();
        int cells = checked(orders * couriers);
        int intLength = checked((2 * cells) + orders + HungarianMatcher.IntScratchLength(orders, couriers));

        // One rental per element type, sliced by Decide: fewer rentals, fewer chances to leak one.
        int[] ints = intPool.Rent(intLength);
        try
        {
            long[] longs = longPool.Rent(HungarianMatcher.LongScratchLength(orders, couriers));
            try
            {
                await travelTimes
                    .FillTravelSecondsAsync(request.Couriers, request.Stores, ints.AsMemory(0, cells), cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                return Decide(policy, request.FoodReadyAt.Span, now, couriers, courierByOrder.Span, ints, longs);
            }
            finally
            {
                longPool.Return(longs);
            }
        }
        finally
        {
            intPool.Return(ints);
        }
    }

    /// <summary>The hot path: synchronous, spans only, no port is called from here on.</summary>
    private static AssignmentSummary Decide(
        DispatchPolicy policy,
        ReadOnlySpan<DateTimeOffset> foodReadyAt,
        DateTimeOffset now,
        int couriers,
        Span<int> courierByOrder,
        Span<int> ints,
        Span<long> longs)
    {
        int orders = foodReadyAt.Length;
        int cells = orders * couriers;
        Span<int> travel = ints[..cells];
        Span<int> cost = ints.Slice(cells, cells);
        Span<int> foodReady = ints.Slice(2 * cells, orders);
        Span<int> scratch = ints[((2 * cells) + orders)..];

        for (int order = 0; order < orders; order++)
        {
            foodReady[order] = checked((int)((foodReadyAt[order] - now).Ticks / TimeSpan.TicksPerSecond));
        }

        switch (policy)
        {
            case DispatchPolicy.Greedy:
                GreedyMatcher.Solve(travel, couriers, courierByOrder, scratch);
                break;
            case DispatchPolicy.Matching:
                CostMatrix.Fill(travel, foodReady, couriers, cost);
                HungarianMatcher.Solve(cost, couriers, courierByOrder, longs, scratch);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(policy));
        }

        return Assignment.Summarize(courierByOrder, travel, foodReady, couriers);
    }
}
