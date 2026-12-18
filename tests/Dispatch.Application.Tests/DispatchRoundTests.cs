using System.Buffers;
using Dispatch.Domain;
using Dispatch.Tests.Shared;
using Xunit;

namespace Dispatch.Application.Tests;

public sealed class DispatchRoundTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
    private static readonly int[] ArticleTravel = [120, 240, 180, 720];

    [Theory]
    [InlineData(DispatchPolicy.Greedy, 0, 1, 540, 240)]
    [InlineData(DispatchPolicy.Matching, 1, 0, 0, 120)]
    public async Task Article_scenario_runs_end_to_end(
        DispatchPolicy policy, int pizzaCourier, int burgerCourier, long foodWait, long courierWait)
    {
        int[] assignment = new int[2];

        AssignmentSummary summary = await CreateRound()
            .RunAsync(policy, ArticleRequest(), assignment, TestContext.Current.CancellationToken);

        Assert.Equal([pizzaCourier, burgerCourier], assignment);
        Assert.Equal(new AssignmentSummary(2, 0, foodWait, courierWait), summary);
    }

    [Fact]
    public async Task Mismatched_arrays_are_rejected()
    {
        RoundRequest request = ArticleRequest() with { FoodReadyAt = new[] { Now } };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => CreateRound()
            .RunAsync(DispatchPolicy.Matching, request, new int[2], TestContext.Current.CancellationToken)
            .AsTask());
    }

    private static DispatchRound CreateRound() =>
        new(new StubTravelTimes(ArticleTravel), new FixedClock(Now), ArrayPool<int>.Shared, ArrayPool<long>.Shared);

    private static RoundRequest ArticleRequest() =>
        new(new GeoPoint[2], new[] { Now.AddMinutes(6), Now.AddMinutes(3) }, new GeoPoint[2]);
}
