using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Domain;
using Xunit;

namespace Dispatch.Simulator.Tests;

public sealed class SimulationTests
{
    private static readonly Scenario Busy = new() { Couriers = 60, Stores = 20, OrdersPerHour = 250 };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Same_scenario_gives_the_same_run_and_another_seed_does_not()
    {
        Run first = await RunAsync(Busy, DispatchPolicy.Matching);
        Run second = await RunAsync(Busy, DispatchPolicy.Matching);
        Run other = await RunAsync(Busy with { Seed = 2 }, DispatchPolicy.Matching);

        Assert.Equal(first.Report.FoodWait, second.Report.FoodWait);
        Assert.Equal(first.Events.Select(WithoutId), second.Events.Select(WithoutId));
        Assert.NotEqual(first.Report.FoodWait, other.Report.FoodWait);
    }

    /// <summary>Rebuilds the story from the events alone, without trusting the simulation's own accounting.</summary>
    [Theory]
    [InlineData(DispatchPolicy.Greedy)]
    [InlineData(DispatchPolicy.Matching)]
    public async Task Events_tell_the_same_story_as_the_report(DispatchPolicy policy)
    {
        (SimulationReport report, List<DispatchEvent> events) = await RunAsync(Busy, policy);
        var orders = new City(Busy).Orders.ToDictionary(order => order.Order.Id);
        var travelTimes = new StraightLineTravelTimeProvider();

        // Every order accepted once and delivered once, by the same person.
        DispatchEvent[] accepted = [.. events.Where(item => item.Offer.Status == OfferStatus.Accepted)];
        Dictionary<OrderId, DispatchEvent> completed = events
            .Where(item => item.Offer.Status == OfferStatus.Completed)
            .ToDictionary(item => item.Offer.Order);
        Assert.Equal(orders.Keys.Order(Comparer<OrderId>.Create((a, b) => a.Value.CompareTo(b.Value))), accepted.Select(item => item.Offer.Order).OrderBy(id => id.Value));
        Assert.All(accepted, item => Assert.Equal(item.Offer.Courier, completed[item.Offer.Order].Offer.Courier));

        // Nobody carries two orders at once.
        foreach (IGrouping<CourierId, DispatchEvent> courier in accepted.GroupBy(item => item.Offer.Courier))
        {
            DateTimeOffset free = DateTimeOffset.MinValue;
            foreach (DispatchEvent item in courier.OrderBy(item => item.OccurredAt))
            {
                Assert.True(item.OccurredAt >= free);
                free = completed[item.Offer.Order].OccurredAt;
            }
        }

        // Going back from the delivery gives the departure, and from it how long the food waited.
        List<int> foodWait = [];
        int[] delivery = new int[1];
        foreach (DispatchEvent item in accepted)
        {
            SimulatedOrder order = orders[item.Offer.Order];
            await travelTimes.FillTravelSecondsAsync(new[] { order.Order.Store }, new[] { order.Customer }, delivery, Token);
            DateTimeOffset departure = completed[order.Order.Id].OccurredAt.AddSeconds(-delivery[0]);
            foodWait.Add((int)(departure - order.Order.FoodReadyAt).TotalSeconds);
        }

        Assert.Equal(foodWait, report.FoodWait);
        Assert.Contains(report.FoodWait, wait => wait > 0);
        Assert.Equal((orders.Count, orders.Count), (report.Orders, report.Delivered));
        Assert.Equal(events.Count(item => item.Offer.Status == OfferStatus.Pending), report.Offers);
    }

    [Fact]
    public async Task Couriers_also_decline_and_ignore()
    {
        List<DispatchEvent> events = (await RunAsync(Busy, DispatchPolicy.Matching)).Events;
        double offers = events.Count(item => item.Offer.Status == OfferStatus.Pending);

        Assert.InRange(events.Count(item => item.Offer.Status == OfferStatus.Accepted) / offers, 0.75, 0.95);
        Assert.Contains(events, item => item.Offer.Status == OfferStatus.Declined);
        Assert.Contains(events, item => item.Offer.Status == OfferStatus.Expired);
    }

    [Fact]
    public async Task Orders_nobody_wants_are_reported_as_not_delivered()
    {
        Scenario scenario = new() { Couriers = 3, Stores = 1, OrdersPerHour = 10, AcceptPercent = 0 };
        SimulationReport report = (await RunAsync(scenario, DispatchPolicy.Matching)).Report;

        Assert.True(report.Orders > 0);
        Assert.Equal((0, 0), (report.Delivered, report.FoodWait.Count));
        Assert.Equal((0.0, 0), (report.MeanFoodWait, report.FoodWaitP95));
    }

    /// <summary>The claim of the README, on evenings other than the ones shown there.</summary>
    [Fact]
    public async Task Matching_keeps_food_waiting_less_when_couriers_are_scarce()
    {
        Pair[] evenings = await Comparison.RunAsync(Busy with { Seed = 1000, OrdersPerHour = 300 }, holdMinutes: 8, seeds: 5, Token);

        Assert.All(evenings, evening => Assert.True(evening.Matching.MeanFoodWait < evening.Greedy.MeanFoodWait));
        Assert.All(evenings, evening => Assert.Equal(evening.Greedy.Orders, evening.Matching.Orders));
    }

    [Fact]
    public void P95_is_the_wait_of_the_last_of_the_95_percent()
    {
        var report = new SimulationReport(DispatchPolicy.Greedy, [.. Enumerable.Range(1, 100).Reverse()], [], 100, 100, 100);
        Assert.Equal((95, 50.5), (report.FoodWaitP95, report.MeanFoodWait));
    }

    private static DispatchEvent WithoutId(DispatchEvent item) => item with { Offer = item.Offer with { Id = default } };

    private static async Task<Run> RunAsync(Scenario scenario, DispatchPolicy policy)
    {
        var publisher = new Collector();
        SimulationReport report = await new Simulation(scenario, new Rules(policy), publisher).RunAsync(Token);
        return new Run(report, publisher.Events);
    }

    private sealed record Run(SimulationReport Report, List<DispatchEvent> Events);

    private sealed class Collector : IEventPublisher
    {
        public List<DispatchEvent> Events { get; } = [];

        public ValueTask PublishAsync(IReadOnlyList<DispatchEvent> events, CancellationToken cancellationToken)
        {
            Events.AddRange(events);
            return ValueTask.CompletedTask;
        }
    }
}
