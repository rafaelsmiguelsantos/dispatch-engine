using System.Buffers;
using System.Net;
using Dispatch.Adapters.TravelTime;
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

    [Fact]
    public async Task Known_routes_allocate_nothing()
    {
#if DEBUG
        Assert.Skip("Allocation is only meaningful in Release: dotnet test -c Release");
#endif
        GeoPoint[] couriers = [.. Enumerable.Range(0, 80).Select(i => new GeoPoint(-23.5005 - (i * 0.001), -46.6005))];
        GeoPoint[] stores = [.. Enumerable.Range(0, 40).Select(i => new GeoPoint(-23.5005, -46.7005 - (i * 0.001)))];
        var travel = new int[couriers.Length * stores.Length];
        using var routes = new OneMinuteRoutes(couriers.Length, stores.Length);
        using var client = new HttpClient(routes) { BaseAddress = new Uri("http://osrm.test") };
        var listener = new LastAnswer();
        var provider = new OsrmTravelTimeProvider(
            () => client, new StraightLineTravelTimeProvider(), listener, TimeProvider.System, new RoutingOptions());
        await provider.FillTravelSecondsAsync(couriers, stores, travel, TestContext.Current.CancellationToken);

        Ask(WarmUpRounds);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Ask(MeasuredRounds);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(travel.Length, listener.Routed);
        Assert.All(travel, seconds => Assert.Equal(60, seconds));

        void Ask(int rounds)
        {
            for (int i = 0; i < rounds; i++)
            {
                ValueTask pending = provider.FillTravelSecondsAsync(couriers, stores, travel, CancellationToken.None);
                if (!pending.IsCompletedSuccessfully)
                {
                    Assert.Fail("Everything is in the cache: there is nothing to wait for.");
                }
            }
        }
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

    private sealed class LastAnswer : ITravelTimeListener
    {
        public int Routed { get; private set; }

        public void Answered(int routed, int estimated) => Routed = routed;

        public void RoutingFailed(Exception exception) => Assert.Fail(exception.ToString());
    }

    private sealed class OneMinuteRoutes(int sources, int destinations) : HttpMessageHandler
    {
        private const string Near = """{"distance":1}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string row = $"[{string.Join(',', Enumerable.Repeat(60, destinations))}]";
            string body = $$"""{"durations":[{{Repeat(row, sources)}}],"sources":[{{Repeat(Near, sources)}}],"destinations":[{{Repeat(Near, destinations)}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
        }

        private static string Repeat(string text, int count) => string.Join(',', Enumerable.Repeat(text, count));
    }
}
