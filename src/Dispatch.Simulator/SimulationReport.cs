using Dispatch.Application;

namespace Dispatch.Simulator;

/// <summary>What one policy did with one scenario. Times in seconds.</summary>
/// <param name="Policy">The policy under test.</param>
/// <param name="FoodWait">One entry per collected order: how long the ready food waited.</param>
/// <param name="CourierWait">One entry per collected order: how long the courier waited at the store.</param>
/// <param name="Orders">Orders placed.</param>
/// <param name="Delivered">Orders delivered. When it is below <paramref name="Orders"/>, the waits leave out the worst cases.</param>
/// <param name="Offers">Offers sent.</param>
internal sealed record SimulationReport(
    DispatchPolicy Policy,
    IReadOnlyList<int> FoodWait,
    IReadOnlyList<int> CourierWait,
    int Orders,
    int Delivered,
    int Offers)
{
    public double MeanFoodWait => FoodWait.Count == 0 ? 0 : FoodWait.Average();

    public double MeanCourierWait => CourierWait.Count == 0 ? 0 : CourierWait.Average();

    /// <summary>95% of the collected orders waited this long or less.</summary>
    public int FoodWaitP95 => FoodWait.Count == 0
        ? 0
        : FoodWait.Order().ElementAt((int)Math.Ceiling(FoodWait.Count * 0.95) - 1);
}
