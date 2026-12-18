using System.Buffers;
using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>What one policy decided. An order left without a courier has <see cref="Assignment.None"/>.</summary>
public sealed record PolicyResult(DispatchPolicy Policy, IReadOnlyList<int> CourierByOrder, AssignmentSummary Summary);

/// <summary>Use case: runs every policy over given travel times, without touching real orders or couriers.</summary>
public sealed class PolicyComparison(TimeProvider clock)
{
    /// <param name="travelSeconds">One row per order and one column per courier.</param>
    /// <param name="foodReadyIn">Time until each order is ready. Negative if it already is.</param>
    /// <param name="cancellationToken">Cancels before the next policy starts.</param>
    public async ValueTask<IReadOnlyList<PolicyResult>> RunAsync(
        int[] travelSeconds, TimeSpan[] foodReadyIn, CancellationToken cancellationToken)
    {
        int orders = foodReadyIn.Length;
        int couriers = travelSeconds.Length / orders;
        var now = new FrozenClock(clock.GetUtcNow());
        var round = new DispatchRound(
            new GivenTravelTimes(travelSeconds), now, ArrayPool<int>.Shared, ArrayPool<long>.Shared);
        var request = new RoundRequest(
            new GeoPoint[orders], // positions do not matter: the travel times are given
            foodReadyIn.Select(wait => now.GetUtcNow() + wait).ToArray(),
            new GeoPoint[couriers]);

        List<PolicyResult> results = [];
        foreach (DispatchPolicy policy in Enum.GetValues<DispatchPolicy>())
        {
            int[] courierByOrder = new int[orders];
            AssignmentSummary summary = await round
                .RunAsync(policy, request, courierByOrder, cancellationToken)
                .ConfigureAwait(false);
            results.Add(new PolicyResult(policy, courierByOrder, summary));
        }

        return results;
    }

    /// <summary>Both policies must see the same instant, or waits would differ by a second.</summary>
    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class GivenTravelTimes(int[] seconds) : ITravelTimeProvider
    {
        public ValueTask FillTravelSecondsAsync(
            ReadOnlyMemory<GeoPoint> couriers,
            ReadOnlyMemory<GeoPoint> stores,
            Memory<int> travelSeconds,
            CancellationToken cancellationToken)
        {
            seconds.CopyTo(travelSeconds);
            return ValueTask.CompletedTask;
        }
    }
}
