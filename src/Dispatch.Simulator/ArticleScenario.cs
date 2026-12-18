using System.Buffers;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Simulator;

internal sealed class ArticleClock : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
}

/// <summary>The article gives travel times directly, so positions are ignored.</summary>
internal sealed class ArticleTravelTimes : ITravelTimeProvider
{
    // Rows: pizza, burger. Columns: Ana, Bruno.
    private static readonly int[] Seconds = [2 * 60, 4 * 60, 3 * 60, 12 * 60];

    public ValueTask FillTravelSecondsAsync(
        ReadOnlyMemory<GeoPoint> couriers,
        ReadOnlyMemory<GeoPoint> stores,
        Memory<int> travelSeconds,
        CancellationToken cancellationToken)
    {
        Seconds.CopyTo(travelSeconds);
        return ValueTask.CompletedTask;
    }
}

/// <summary>The scenario published in the article: 20:00, two free couriers, two orders.</summary>
internal static class ArticleScenario
{
    public static async Task WriteAsync(TextWriter output, CancellationToken cancellationToken)
    {
        string[] couriers = ["Ana", "Bruno"];
        string[] orders = ["pizza", "hambúrguer"];
        TimeProvider clock = new ArticleClock();
        DateTimeOffset now = clock.GetUtcNow();

        var request = new RoundRequest(
            new GeoPoint[orders.Length],
            new[] { now.AddMinutes(6), now.AddMinutes(3) },
            new GeoPoint[couriers.Length]);
        var round = new DispatchRound(new ArticleTravelTimes(), clock, ArrayPool<int>.Shared, ArrayPool<long>.Shared);
        int[] courierByOrder = new int[orders.Length];

        foreach (DispatchPolicy policy in Enum.GetValues<DispatchPolicy>())
        {
            AssignmentSummary summary = await round.RunAsync(policy, request, courierByOrder, cancellationToken);
            string pairs = string.Join(", ", courierByOrder.Select((courier, order) => $"{couriers[courier]} -> {orders[order]}"));
            output.WriteLine(
                $"{policy,-8} | {pairs,-36} | comida esperando: {summary.FoodWaitSeconds / 60} min | espera dos entregadores: {summary.CourierWaitSeconds / 60} min");
        }
    }
}
