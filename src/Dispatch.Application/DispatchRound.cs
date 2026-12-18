using System.Buffers;
using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>Use case: decides one round. Fetches travel times first, then hands plain buffers to the domain.</summary>
/// <param name="travelTimes">Answers how long each courier takes to each store.</param>
/// <param name="clock">Source of the round's "now".</param>
/// <param name="intPool">Pool for the matrices.</param>
/// <param name="longPool">Pool for the matcher's scratch space.</param>
/// <param name="maxTravel">Pairs farther than this are infeasible. Null means no limit.</param>
public sealed class DispatchRound(
    ITravelTimeProvider travelTimes,
    TimeProvider clock,
    ArrayPool<int> intPool,
    ArrayPool<long> longPool,
    TimeSpan? maxTravel = null)
{
    private readonly int _maxTravelSeconds =
        maxTravel is { } limit ? checked((int)limit.TotalSeconds) : CostMatrix.Infeasible;

    /// <summary>Length of the <c>int</c> buffer a round rents: both matrices, ready times and scratch.</summary>
    public static int IntBufferLength(int orders, int couriers) =>
        checked((2 * orders * couriers) + orders + HungarianMatcher.IntScratchLength(orders, couriers));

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

        // One rental per element type, sliced by Decide: fewer rentals, fewer chances to leak one.
        int[] ints = intPool.Rent(IntBufferLength(orders, couriers));
        try
        {
            long[] longs = longPool.Rent(HungarianMatcher.LongScratchLength(orders, couriers));
            try
            {
                await travelTimes
                    .FillTravelSecondsAsync(request.Couriers, request.Stores, ints.AsMemory(0, cells), cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                foreach (int cell in request.BlockedCells.Span)
                {
                    ints[cell] = CostMatrix.Infeasible; // travel times come first in the buffer
                }

                return Decide(policy, request.FoodReadyAt.Span, now, couriers, _maxTravelSeconds, courierByOrder.Span, ints, longs);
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
        int maxTravelSeconds,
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

        foreach (ref int seconds in travel)
        {
            if (seconds > maxTravelSeconds)
            {
                seconds = CostMatrix.Infeasible;
            }
        }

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
                CostMatrix.AddDelayPriority(cost, foodReady, couriers);
                HungarianMatcher.Solve(cost, couriers, courierByOrder, longs, scratch);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(policy));
        }

        return Assignment.Summarize(courierByOrder, travel, foodReady, couriers);
    }
}
