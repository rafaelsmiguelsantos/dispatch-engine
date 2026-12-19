using System.Globalization;
using System.Net;
using System.Text;
using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Domain;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Dispatch.Adapters.Tests;

public sealed class OsrmTests : IDisposable
{
    private static readonly GeoPoint Ana = new(-23.5501, -46.6301);
    private static readonly GeoPoint Bruno = new(-23.5601, -46.6401);
    private static readonly GeoPoint Pizzeria = new(-23.5551, -46.6351);
    private static readonly GeoPoint Burger = new(-23.5651, -46.6451);

    private readonly FakeTimeProvider _clock = new();
    private readonly FakeOsrm _server = new();
    private readonly Listener _listener = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task Times_come_from_the_streets_and_go_from_the_courier_to_the_store()
    {
        int[] travel = await AskAsync(NewProvider(), [Ana, Bruno], [Pizzeria, Burger]);

        Assert.Equal([Expected(Ana, Pizzeria), Expected(Bruno, Pizzeria), Expected(Ana, Burger), Expected(Bruno, Burger)], travel);
        Assert.Equal((4, 0), _listener.Last);
    }

    [Fact]
    public async Task Same_places_are_asked_once_and_remembered_for_a_while()
    {
        OsrmTravelTimeProvider provider = NewProvider();
        GeoPoint nextToAna = new(Ana.Latitude - 0.0002, Ana.Longitude - 0.0002);
        int[] travel = await AskAsync(provider, [Ana, nextToAna], [Pizzeria, Pizzeria]);
        Assert.Single(travel.Distinct());
        Assert.Equal(1, _server.PairsAsked);

        await AskAsync(provider, [Ana], [Pizzeria]);
        Assert.Equal(1, _server.Requests);

        await AskAsync(provider, [Ana, Bruno], [Pizzeria]); // only Bruno is new
        Assert.Equal(2, _server.PairsAsked);

        _clock.Advance(new RoutingOptions().CacheLifetime);
        await AskAsync(provider, [Ana], [Pizzeria]);
        Assert.Equal(3, _server.Requests);
    }

    [Fact]
    public async Task Big_round_is_split_into_requests_the_server_accepts()
    {
        GeoPoint[] couriers = [.. Enumerable.Range(0, 25).Select(i => new GeoPoint(-23.5005 - (i * 0.001), -46.6005))];
        GeoPoint[] stores = [.. Enumerable.Range(0, 12).Select(i => new GeoPoint(-23.5005, -46.7005 - (i * 0.001)))];
        OsrmTravelTimeProvider provider = NewProvider(new RoutingOptions { MaxLocations = 10 });

        int[] travel = await AskAsync(provider, couriers, stores);

        Assert.Equal(6, _server.Requests);
        Assert.True(_server.LargestSide <= 10);
        Assert.Equal(from store in stores from courier in couriers select Expected(courier, store), travel);
    }

    [Fact]
    public async Task Cache_is_bounded_and_a_round_larger_than_it_is_still_right()
    {
        OsrmTravelTimeProvider provider = NewProvider(new RoutingOptions { CacheCapacity = 20 });
        for (int round = 0; round < 10; round++)
        {
            GeoPoint[] couriers = [.. Enumerable.Range(round * 5, 30).Select(i => new GeoPoint(-23.5005 - (i * 0.001), -46.6005))];
            Assert.Equal(couriers.Select(courier => Expected(courier, Pizzeria)), await AskAsync(provider, couriers, [Pizzeria]));
            Assert.InRange(provider.Cached, 1, 20);
        }
    }

    [Fact]
    public async Task Places_with_no_way_between_them_are_infeasible_and_places_off_the_map_are_estimated()
    {
        _server.NoWayTo = Burger;
        _server.OffTheMap = Bruno;
        OsrmTravelTimeProvider provider = NewProvider();
        int[] estimated = await AskAsync(new StraightLineTravelTimeProvider(), [Bruno], [Pizzeria]);

        int[] travel = await AskAsync(provider, [Ana, Bruno], [Pizzeria, Burger]);
        Assert.Equal([Expected(Ana, Pizzeria), estimated[0], CostMatrix.Infeasible], travel[..3]);
        Assert.Equal((2, 2), _listener.Last);

        Assert.Equal(travel, await AskAsync(provider, [Ana, Bruno], [Pizzeria, Burger]));
        Assert.Equal(1, _server.Requests);
    }

    [Fact]
    public async Task Server_that_fails_is_left_alone_for_a_while_and_then_tried_again()
    {
        var options = new RoutingOptions();
        OsrmTravelTimeProvider provider = NewProvider(options);
        int[] straight = await AskAsync(new StraightLineTravelTimeProvider(), [Ana], [Pizzeria]);
        _server.Status = HttpStatusCode.InternalServerError;

        for (int round = 0; round < 10; round++)
        {
            Assert.Equal(straight, await AskAsync(provider, [Ana], [Pizzeria]));
            Assert.Equal((0, 1), _listener.Last);
        }

        Assert.Equal(options.FailuresBeforePause, _server.Requests);
        Assert.Equal(options.FailuresBeforePause, _listener.Failures.Count);

        _clock.Advance(options.Pause); // still down: one attempt and back to the pause
        await AskAsync(provider, [Ana], [Pizzeria]);
        await AskAsync(provider, [Ana], [Pizzeria]);
        Assert.Equal(options.FailuresBeforePause + 1, _server.Requests);

        _server.Status = HttpStatusCode.OK;
        _clock.Advance(options.Pause);
        Assert.Equal([Expected(Ana, Pizzeria)], await AskAsync(provider, [Ana], [Pizzeria]));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"code":"Ok","durations":[[1,2]],"sources":[],"destinations":[]}""")]
    public async Task Nonsense_from_the_server_becomes_an_estimate(string body)
    {
        _server.Body = body;
        Assert.Equal(
            await AskAsync(new StraightLineTravelTimeProvider(), [Ana], [Pizzeria]),
            await AskAsync(NewProvider(), [Ana], [Pizzeria]));
        Assert.Single(_listener.Failures);
    }

    [Fact]
    public async Task Slow_server_does_not_hold_the_round_and_what_arrived_in_time_is_used()
    {
        // Two blocks: the first answers, the second hangs until the timeout.
        _server.HangAfter = 1;
        var options = new RoutingOptions { MaxLocations = 1, ParallelRequests = 1 };
        var travel = new int[2];
        Task asking = NewProvider(options).FillTravelSecondsAsync(new[] { Ana, Bruno }, new[] { Pizzeria }, travel, Token).AsTask();
        await _server.Hanging.Task.WaitAsync(Token);
        Assert.False(asking.IsCompleted);

        _clock.Advance(options.Timeout);
        await asking;

        Assert.IsType<TimeoutException>(Assert.Single(_listener.Failures));
        Assert.Equal((1, 1), _listener.Last);
        Assert.Equal(1, new[] { Expected(Ana, Pizzeria), Expected(Bruno, Pizzeria) }.Zip(travel).Count(pair => pair.First == pair.Second));
        Assert.Equal(0, _server.Running);
    }

    [Fact]
    public async Task Cancelled_round_is_cancelled_and_not_taken_for_a_failure()
    {
        _server.HangAfter = 0;
        using var cancel = new CancellationTokenSource();
        Task asking = NewProvider().FillTravelSecondsAsync(new[] { Ana }, new[] { Pizzeria }, new int[1], cancel.Token).AsTask();
        await _server.Hanging.Task.WaitAsync(Token);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        Assert.Empty(_listener.Failures);
    }

    private static async Task<int[]> AskAsync(ITravelTimeProvider provider, GeoPoint[] couriers, GeoPoint[] stores)
    {
        var travel = new int[couriers.Length * stores.Length];
        await provider.FillTravelSecondsAsync(couriers, stores, travel, Token);
        return travel;
    }

    /// <summary>Different for each pair and each direction, so that a swap would show.</summary>
    private static int Expected(GeoPoint from, GeoPoint to) => FakeOsrm.Seconds(Center(from), Center(to));

    private static (double, double) Center(GeoPoint point) => (Snap(point.Latitude), Snap(point.Longitude));

    private static double Snap(double degrees) => Math.Round((Math.Floor(degrees / 0.001) + 0.5) * 0.001, 6);

    private OsrmTravelTimeProvider NewProvider(RoutingOptions? options = null) =>
        new(() => _server.Client, new StraightLineTravelTimeProvider(), _listener, _clock, options ?? new RoutingOptions());

    private sealed class Listener : ITravelTimeListener
    {
        public (int Routed, int Estimated) Last { get; private set; }

        public List<Exception> Failures { get; } = [];

        public void Answered(int routed, int estimated) => Last = (routed, estimated);

        public void RoutingFailed(Exception exception) => Failures.Add(exception);
    }

    /// <summary>Speaks the table protocol of OSRM, and misbehaves on request.</summary>
    private sealed class FakeOsrm : HttpMessageHandler
    {
        private int _requests;
        private int _running;

        public FakeOsrm() => Client = new HttpClient(this) { BaseAddress = new Uri("http://osrm.test/") };

        public HttpClient Client { get; }

        public int Requests => _requests;

        public int Running => _running;

        public int PairsAsked { get; private set; }

        public int LargestSide { get; private set; }

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string? Body { get; set; }

        public GeoPoint? NoWayTo { get; set; }

        public GeoPoint? OffTheMap { get; set; }

        public int HangAfter { get; set; } = int.MaxValue;

        public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static int Seconds((double Latitude, double Longitude) from, (double Latitude, double Longitude) to) =>
            (int)Math.Round((Math.Abs(from.Latitude - to.Latitude) * 20_000) + (Math.Abs(from.Longitude - to.Longitude) * 10_000))
            + (from.Latitude > to.Latitude ? 7 : 0);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _running);
            try
            {
                if (Interlocked.Increment(ref _requests) > HangAfter)
                {
                    Hanging.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                return new HttpResponseMessage(Status) { Content = new StringContent(Body ?? Answer(request.RequestUri!), Encoding.UTF8, "application/json") };
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        private string Answer(Uri uri)
        {
            (double Latitude, double Longitude)[] places = [.. uri.Segments[^1].Split(';').Select(Parse)];
            Dictionary<string, int[]> query = uri.Query.TrimStart('?').Split('&').Select(part => part.Split('='))
                .Where(part => part[0] != "annotations")
                .ToDictionary(part => part[0], part => part[1].Split(';').Select(int.Parse).ToArray());
            int[] from = query["sources"];
            int[] to = query["destinations"];
            lock (this)
            {
                PairsAsked += from.Length * to.Length;
                LargestSide = Math.Max(LargestSide, Math.Max(from.Length, to.Length));
            }

            IEnumerable<string> rows = from.Select(source => "[" + string.Join(',', to.Select(target =>
                Is(places[target], NoWayTo) ? "null" : Seconds(places[source], places[target]).ToString(CultureInfo.InvariantCulture))) + "]");
            return $$"""{"code":"Ok","durations":[{{string.Join(',', rows)}}],"sources":[{{Waypoints(from)}}],"destinations":[{{Waypoints(to)}}]}""";

            string Waypoints(int[] indexes) =>
                string.Join(',', indexes.Select(index => $$"""{"distance":{{(Is(places[index], OffTheMap) ? 9000 : 12)}},"name":""}"""));
        }

        private static bool Is((double, double) place, GeoPoint? point) => point is { } given && place == Center(given);

        private static (double, double) Parse(string place)
        {
            string[] parts = place.Split(',');
            return (double.Parse(parts[1], CultureInfo.InvariantCulture), double.Parse(parts[0], CultureInfo.InvariantCulture));
        }
    }
}
