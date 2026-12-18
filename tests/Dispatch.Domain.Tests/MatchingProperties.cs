using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using Xunit;

namespace Dispatch.Domain.Tests;

public sealed record Round(int Orders, int Couriers, int[] Travel, int[] FoodReady);

public static class RoundGenerator
{
    /// <summary>Small enough for brute force; mixes square, rectangular and infeasible cases.</summary>
    public static Arbitrary<Round> Rounds()
    {
        Gen<int> reachable = Gen.Choose(0, 1800);
        Gen<int> travel = Gen.Frequency((8, reachable), (2, Gen.Constant(CostMatrix.Infeasible)));

        return (from orders in Gen.Choose(0, 6)
                from couriers in Gen.Choose(0, 6)
                from minutes in travel.ArrayOf(orders * couriers)
                from ready in Gen.Choose(-600, 1800).ArrayOf(orders)
                select new Round(orders, couriers, minutes, ready)).ToArbitrary();
    }
}

[Properties(Arbitrary = [typeof(RoundGenerator)], MaxTest = 1000)]
public sealed class MatchingProperties
{
    [Property]
    public void No_courier_gets_two_orders_and_no_pair_is_infeasible(Round round)
    {
        foreach (int[] assignment in new[] { Greedy(round), Matching(round) })
        {
            int[] used = [.. assignment.Where(courier => courier != Assignment.None)];
            Assert.Equal(used.Length, used.Distinct().Count());
            Assert.All(
                assignment.Index().Where(pair => pair.Item != Assignment.None),
                pair => Assert.NotEqual(CostMatrix.Infeasible, round.Travel[(pair.Index * round.Couriers) + pair.Item]));
        }
    }

    [Property]
    public void Matching_equals_the_brute_force_optimum(Round round)
    {
        int[] cost = Solver.Cost(round.Travel, round.FoodReady, round.Couriers);

        Assert.Equal(BruteForce(cost, round.Couriers, order: 0, round.Orders, usedCouriers: 0), Score(round, Matching(round)));
    }

    [Property]
    public void Matching_is_never_worse_than_greedy(Round round)
    {
        (int Unassigned, long Cost) matching = Score(round, Matching(round));
        (int Unassigned, long Cost) greedy = Score(round, Greedy(round));

        // Served orders come first: with the same number served, the cost is never higher.
        Assert.True(matching.CompareTo(greedy) <= 0, $"matching {matching}, greedy {greedy}");
    }

    [Property]
    public void Delay_priority_changes_nothing_when_every_order_is_served(Round round)
    {
        (int Unassigned, long Cost) plain = Score(round, Matching(round));
        (int Unassigned, long Cost) prioritized = Score(round, MatchingByDelay(round));

        // It may pick other orders to leave out, but never serves fewer of them.
        Assert.Equal(plain.Unassigned, prioritized.Unassigned);
        if (plain.Unassigned == 0)
        {
            Assert.Equal(plain.Cost, prioritized.Cost);
        }
    }

    private static int[] MatchingByDelay(Round round)
    {
        int[] cost = Solver.Cost(round.Travel, round.FoodReady, round.Couriers);
        CostMatrix.AddDelayPriority(cost, round.FoodReady, round.Couriers);
        return Solver.Hungarian(cost, round.Orders, round.Couriers);
    }

    private static int[] Greedy(Round round) => Solver.Greedy(round.Travel, round.Orders, round.Couriers);

    private static int[] Matching(Round round) =>
        Solver.Hungarian(Solver.Cost(round.Travel, round.FoodReady, round.Couriers), round.Orders, round.Couriers);

    private static (int Unassigned, long Cost) Score(Round round, int[] assignment)
    {
        AssignmentSummary summary = Assignment.Summarize(assignment, round.Travel, round.FoodReady, round.Couriers);
        return (summary.UnassignedOrders, summary.FoodWaitSeconds);
    }

    private static (int Unassigned, long Cost) BruteForce(int[] cost, int couriers, int order, int orders, int usedCouriers)
    {
        if (order == orders)
        {
            return (0, 0);
        }

        (int Unassigned, long Cost) best = BruteForce(cost, couriers, order + 1, orders, usedCouriers);
        best.Unassigned++;
        for (int courier = 0; courier < couriers; courier++)
        {
            int cell = cost[(order * couriers) + courier];
            if (cell != CostMatrix.Infeasible && (usedCouriers & (1 << courier)) == 0)
            {
                (int Unassigned, long Cost) rest = BruteForce(cost, couriers, order + 1, orders, usedCouriers | (1 << courier));
                rest.Cost += cell;
                best = rest.CompareTo(best) < 0 ? rest : best;
            }
        }

        return best;
    }
}
