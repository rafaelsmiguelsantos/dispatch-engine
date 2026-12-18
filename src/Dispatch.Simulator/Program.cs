using System.Buffers;
using Dispatch.Application;
using Dispatch.Domain;
using Dispatch.Simulator;

// The scenario published in the article: 20:00, two free couriers, two orders.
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
    AssignmentSummary summary = await round.RunAsync(policy, request, courierByOrder, CancellationToken.None);
    string pairs = string.Join(", ", courierByOrder.Select((courier, order) => $"{couriers[courier]} -> {orders[order]}"));
    Console.WriteLine(
        $"{policy,-8} | {pairs,-36} | comida esperando: {summary.FoodWaitSeconds / 60} min | espera dos entregadores: {summary.CourierWaitSeconds / 60} min");
}
