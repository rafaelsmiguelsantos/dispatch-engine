using System.Buffers;
using Dispatch.Application;
using Dispatch.Domain;
using Dispatch.Tests.Shared;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

// Allocation is measured per thread, but a parallel test could still trigger pool trimming.
[assembly: Parallelization(Mode = ParallelMode.None)]

namespace Dispatch.Memory.Tests;

/// <summary>Memory test no. 1: a warmed-up round allocates 0 bytes, buffers and async plumbing included.</summary>
public sealed class ZeroAllocationTests
{
    private const int WarmUpRounds = 50;
    private const int MeasuredRounds = 200;

    [Theory]
    [InlineData(DispatchPolicy.Greedy, 60, 60)]
    [InlineData(DispatchPolicy.Matching, 60, 60)]
    [InlineData(DispatchPolicy.Matching, 40, 80)]
    [InlineData(DispatchPolicy.Matching, 80, 40)]
    public void Warm_round_allocates_nothing(DispatchPolicy policy, int orders, int couriers)
    {
#if DEBUG
        // Debug builds compile async state machines as classes, so they always allocate.
        Assert.Skip("Allocation is only meaningful in Release: dotnet test -c Release");
#endif
        var now = new DateTimeOffset(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
        var random = new Random(42);
        int[] travel = [.. Enumerable.Range(0, orders * couriers).Select(_ => random.Next(60, 1800))];
        DateTimeOffset[] foodReady = [.. Enumerable.Range(0, orders).Select(_ => now.AddSeconds(random.Next(-300, 1200)))];
        var request = new RoundRequest(new GeoPoint[orders], foodReady, new GeoPoint[couriers]);
        var round = new DispatchRound(
            new StubTravelTimes(travel),
            new FixedClock(now),
            ArrayPool<int>.Create(DispatchRound.IntBufferLength(orders, couriers), 1),
            ArrayPool<long>.Create(HungarianMatcher.LongScratchLength(orders, couriers), 1));
        int[] assignment = new int[orders];

        RunRounds(round, policy, request, assignment, WarmUpRounds);
        long before = GC.GetAllocatedBytesForCurrentThread();
        RunRounds(round, policy, request, assignment, MeasuredRounds);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    private static void RunRounds(
        DispatchRound round, DispatchPolicy policy, RoundRequest request, int[] assignment, int count)
    {
        for (int i = 0; i < count; i++)
        {
            ValueTask<AssignmentSummary> pending = round.RunAsync(policy, request, assignment, CancellationToken.None);

            // The stub answers synchronously, so the round never leaves this thread.
            if (pending.IsCompletedSuccessfully)
            {
                _ = pending.Result;
            }
            else
            {
                Assert.Fail("The round should complete synchronously.");
            }
        }
    }
}
