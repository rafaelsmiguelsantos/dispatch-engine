using Dispatch.Application;
using Dispatch.Domain;
using Dispatch.Tests.Shared;
using Xunit;

namespace Dispatch.Memory.Tests;

/// <summary>Memory test no. 2: every rented buffer goes back, whatever way the round ends.</summary>
public sealed class PoolBalanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);

    private readonly CountingArrayPool<int> _ints = new();
    private readonly CountingArrayPool<long> _longs = new();

    [Theory]
    [InlineData(DispatchPolicy.Greedy)]
    [InlineData(DispatchPolicy.Matching)]
    public async Task Balanced_after_success(DispatchPolicy policy)
    {
        await RunAsync(policy, before: _ => Task.Delay(1, TestContext.Current.CancellationToken), CancellationToken.None);

        AssertBalanced();
    }

    [Fact]
    public async Task Balanced_after_provider_failure()
    {
        await Assert.ThrowsAsync<TimeoutException>(() =>
            RunAsync(DispatchPolicy.Matching, _ => throw new TimeoutException(), CancellationToken.None));

        AssertBalanced();
    }

    [Fact]
    public async Task Balanced_after_failure_inside_the_decision()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            RunAsync((DispatchPolicy)99, before: null, CancellationToken.None));

        AssertBalanced();
    }

    [Fact]
    public async Task Balanced_after_cancellation_while_waiting_for_travel_times()
    {
        using var source = new CancellationTokenSource();
        Task run = RunAsync(DispatchPolicy.Matching, token => Task.Delay(Timeout.Infinite, token), source.Token);
        Assert.Equal(1, _ints.Rented);
        Assert.Equal(0, _ints.Returned);

        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        AssertBalanced();
    }

    private async Task RunAsync(DispatchPolicy policy, Func<CancellationToken, Task>? before, CancellationToken token)
    {
        var round = new DispatchRound(new StubTravelTimes([120, 240, 180, 720], before), new FixedClock(Now), _ints, _longs);
        var request = new RoundRequest(new GeoPoint[2], new[] { Now.AddMinutes(6), Now.AddMinutes(3) }, new GeoPoint[2]);
        await round.RunAsync(policy, request, new int[2], token);
    }

    private void AssertBalanced()
    {
        Assert.True(_ints.Rented > 0 && _longs.Rented > 0);
        Assert.Equal(_ints.Rented, _ints.Returned);
        Assert.Equal(_longs.Rented, _longs.Returned);
    }
}
