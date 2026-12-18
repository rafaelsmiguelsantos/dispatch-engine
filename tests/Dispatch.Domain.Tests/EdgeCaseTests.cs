using Xunit;

namespace Dispatch.Domain.Tests;

public sealed class EdgeCaseTests
{
    private const int X = CostMatrix.Infeasible;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 3)]
    [InlineData(3, 0)]
    public void Empty_rounds_assign_nobody(int orders, int couriers)
    {
        Assert.All(Solver.Greedy([], orders, couriers), courier => Assert.Equal(Assignment.None, courier));
        Assert.All(Solver.Hungarian([], orders, couriers), courier => Assert.Equal(Assignment.None, courier));
    }

    [Fact]
    public void Fully_infeasible_round_assigns_nobody()
    {
        Assert.Equal([Assignment.None, Assignment.None], Solver.Greedy([X, X, X, X], 2, 2));
        Assert.Equal([Assignment.None, Assignment.None], Solver.Hungarian([X, X, X, X], 2, 2));
    }

    // Order 0 only reaches courier 0; serving both orders costs 1,000 instead of 1.
    [Fact]
    public void Matching_serves_more_orders_even_when_that_costs_more() =>
        Assert.Equal([0, 1], Solver.Hungarian([500, X, 1, 500], 2, 2));

    [Fact]
    public void Infeasible_travel_stays_infeasible_and_a_huge_wait_does_not_become_infeasible() =>
        Assert.Equal([X, X - 1], Solver.Cost([X, X - 1], [-10], couriers: 2));

    [Fact]
    public void Delay_priority_is_the_same_for_every_courier_and_keeps_infeasible_pairs()
    {
        int[] cost = [10, X, 0, X - 5];
        CostMatrix.AddDelayPriority(cost, [-60, 40], couriers: 2);

        Assert.Equal([10, X, 200, X - 1], cost);
    }

    [Fact]
    public void Food_ready_before_the_round_counts_the_time_already_waited() =>
        Assert.Equal(new Pickup(60, FoodWaitSeconds: 180, CourierWaitSeconds: 0), Pickup.At(60, -120));

    [Fact]
    public void Wrong_shapes_and_negative_values_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Solver.Greedy([1, 2, 3], 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => Solver.Hungarian([1, 2, 3], 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => Solver.Hungarian([-1], 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Solver.Cost([-1], [0], 1));
    }
}
