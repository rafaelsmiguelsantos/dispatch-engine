using Xunit;

namespace Dispatch.Domain.Tests;

/// <summary>Acceptance test no. 1. The numbers come from the published article and never change.</summary>
public sealed class ArticleScenarioTests
{
    private const int Minute = 60;
    private const int Ana = 0;
    private const int Bruno = 1;

    // Rows: pizza, burger. Columns: Ana, Bruno.
    private static readonly int[] Travel = [2 * Minute, 4 * Minute, 3 * Minute, 12 * Minute];
    private static readonly int[] FoodReady = [6 * Minute, 3 * Minute];

    [Fact]
    public void Greedy_leaves_food_waiting_nine_minutes()
    {
        int[] assignment = Solver.Greedy(Travel, orders: 2, couriers: 2);

        Assert.Equal([Ana, Bruno], assignment);
        Assert.Equal(
            new AssignmentSummary(2, 0, FoodWaitSeconds: 9 * Minute, CourierWaitSeconds: 4 * Minute),
            Assignment.Summarize(assignment, Travel, FoodReady, couriers: 2));
    }

    [Fact]
    public void Matching_leaves_no_food_waiting()
    {
        int[] assignment = Solver.Hungarian(Solver.Cost(Travel, FoodReady, 2), orders: 2, couriers: 2);

        Assert.Equal([Bruno, Ana], assignment);
        Assert.Equal(
            new AssignmentSummary(2, 0, FoodWaitSeconds: 0, CourierWaitSeconds: 2 * Minute),
            Assignment.Summarize(assignment, Travel, FoodReady, couriers: 2));
    }

    [Theory]
    [InlineData(Ana)]
    [InlineData(Bruno)]
    public void Pizza_leaves_at_20h06_under_both_policies(int courier) =>
        Assert.Equal(6 * Minute, Pickup.At(Travel[courier], FoodReady[0]).DepartureSeconds);

    [Fact]
    public void Variation_with_pizza_already_ready_still_sends_Bruno_to_the_pizza()
    {
        int[] foodReady = [0, 3 * Minute];
        int[] assignment = Solver.Hungarian(Solver.Cost(Travel, foodReady, 2), orders: 2, couriers: 2);

        Assert.Equal([Bruno, Ana], assignment);
        Assert.Equal(4 * Minute, Assignment.Summarize(assignment, Travel, foodReady, 2).FoodWaitSeconds);
        Assert.Equal(11 * Minute, Assignment.Summarize([Ana, Bruno], Travel, foodReady, 2).FoodWaitSeconds);
    }
}
