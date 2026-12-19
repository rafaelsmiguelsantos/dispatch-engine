using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dispatch.Adapters.Api;
using Dispatch.Adapters.Api.Grpc;
using Dispatch.Adapters.JsonLines;
using Dispatch.Application;
using Dispatch.Domain;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Dispatch.Integration.Tests;

public sealed class ApiTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Order_goes_from_the_position_to_the_delivery()
    {
        await using var engine = new EngineServer();
        await FullDeliveryAsync(engine);
    }

    /// <summary>The same life cycle in both storages. The PostgreSQL tests call it too.</summary>
    internal static async Task FullDeliveryAsync(EngineServer engine)
    {
        OrderRequest order = EngineServer.NewOrder();
        Assert.Equal(HttpStatusCode.Created, await engine.PlaceAsync(10, order));
        Assert.Equal(HttpStatusCode.OK, await engine.PlaceAsync(10, order));
        Assert.Equal(HttpStatusCode.Conflict, await engine.PlaceAsync(10, order with { Store = new Position(1, 1) }));
        Assert.Null(await engine.FindOfferAsync(1));

        await engine.ReportAsync(EngineServer.Reading(courier: 1));
        CourierOfferResponse current = await engine.WaitForOfferAsync(1);
        Assert.Equal((10, OfferStatus.Pending, order.Store), (current.Offer.OrderId, current.Offer.Status, current.Store));

        Guid id = current.Offer.Id;
        Assert.Equal(HttpStatusCode.NotFound, (await engine.AnswerAsync(id, "accept", courier: 2)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await engine.AnswerAsync(id, "accept", courier: 1, version: 9)).Status);

        (HttpStatusCode Status, OfferResponse? Offer) accepted = await engine.AnswerAsync(id, "accept", courier: 1);
        Assert.Equal((HttpStatusCode.OK, OfferStatus.Accepted), (accepted.Status, accepted.Offer!.Status));
        Assert.Equal(accepted, await engine.AnswerAsync(id, "accept", courier: 1));
        Assert.Equal(accepted, await engine.AnswerAsync(id, "", courier: 1)); // just asking
        Assert.Equal(HttpStatusCode.NotFound, (await engine.AnswerAsync(id, "", courier: 2)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await engine.AnswerAsync(id, "decline", courier: 1)).Status);

        Assert.Equal(OfferStatus.Completed, (await engine.AnswerAsync(id, "complete", courier: 1)).Offer!.Status);
        Assert.Null(await engine.FindOfferAsync(1));
        Assert.Equal(HttpStatusCode.OK, await engine.PlaceAsync(10, order));
        Assert.Equal(HttpStatusCode.Conflict, await engine.CancelAsync(10));
    }

    [Fact]
    public async Task Cancelled_order_disappears_for_the_courier_and_cannot_come_back()
    {
        await using var engine = new EngineServer();
        OrderRequest order = EngineServer.NewOrder();
        await engine.PlaceAsync(10, order);
        await engine.ReportAsync(EngineServer.Reading(courier: 1));
        Guid offer = (await engine.WaitForOfferAsync(1)).Offer.Id;
        await engine.AnswerAsync(offer, "accept", courier: 1);

        Assert.Equal(HttpStatusCode.NotFound, await engine.CancelAsync(10, store: "another store"));
        Assert.Equal(HttpStatusCode.NotFound, await engine.CancelAsync(99));
        Assert.Equal(HttpStatusCode.NoContent, await engine.CancelAsync(10));
        Assert.Equal(HttpStatusCode.NoContent, await engine.CancelAsync(10));

        Assert.Null(await engine.FindOfferAsync(1));
        Assert.Equal(OfferStatus.Cancelled, (await engine.AnswerAsync(offer, "", courier: 1)).Offer!.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await engine.AnswerAsync(offer, "complete", courier: 1)).Status);
        Assert.Equal(HttpStatusCode.Conflict, await engine.PlaceAsync(10, order));
    }

    [Fact]
    public async Task Nobody_acts_without_a_valid_token_or_for_someone_else()
    {
        await using var engine = new EngineServer();
        string store = EngineServer.NewToken("store", "pizzeria");
        string courier = EngineServer.NewToken("courier", "1");
        string offer = $"/offers/{Guid.NewGuid()}";
        (HttpMethod Method, string Path, string? Token, HttpStatusCode Expected)[] cases =
        [
            (HttpMethod.Delete, "/orders/1", null, HttpStatusCode.Unauthorized),
            (HttpMethod.Delete, "/orders/1", "nonsense", HttpStatusCode.Unauthorized),
            (HttpMethod.Delete, "/orders/1", EngineServer.NewToken("store", "x", TimeSpan.FromMinutes(-10)), HttpStatusCode.Unauthorized),
            (HttpMethod.Delete, "/orders/1", EngineServer.NewToken("store", "x", key: new byte[32]), HttpStatusCode.Unauthorized),
            (HttpMethod.Delete, "/orders/1", courier, HttpStatusCode.Forbidden),
            (HttpMethod.Delete, "/orders/1", EngineServer.NewToken("admin", "x"), HttpStatusCode.Forbidden),
            (HttpMethod.Delete, "/orders/1", EngineServer.NewToken("store", " "), HttpStatusCode.Forbidden),
            (HttpMethod.Delete, "/orders/1", store, HttpStatusCode.NotFound),
            (HttpMethod.Get, "/couriers/1/offer", null, HttpStatusCode.Unauthorized),
            (HttpMethod.Get, "/couriers/1/offer", store, HttpStatusCode.Forbidden),
            (HttpMethod.Get, "/couriers/2/offer", courier, HttpStatusCode.Forbidden),
            (HttpMethod.Get, "/couriers/1/offer", EngineServer.NewToken("courier", "Ana"), HttpStatusCode.Forbidden),
            (HttpMethod.Get, "/couriers/1/offer", courier, HttpStatusCode.NoContent),
            (HttpMethod.Get, offer, null, HttpStatusCode.Unauthorized),
            (HttpMethod.Post, offer + "/accept", null, HttpStatusCode.Unauthorized),
            (HttpMethod.Post, offer + "/decline", null, HttpStatusCode.Unauthorized),
            (HttpMethod.Post, offer + "/complete", null, HttpStatusCode.Unauthorized),
            (HttpMethod.Post, offer + "/complete", store, HttpStatusCode.Forbidden),
            (HttpMethod.Get, "/health", null, HttpStatusCode.OK),
        ];

        foreach ((HttpMethod method, string path, string? token, HttpStatusCode expected) in cases)
        {
            using HttpResponseMessage response = await engine.SendAsync(method, path, token);
            Assert.True(expected == response.StatusCode, $"{method} {path} -> {response.StatusCode}, expected {expected}");
        }
    }

    [Fact]
    public async Task Position_stream_belongs_to_one_courier_and_ends_with_the_token()
    {
        await using var engine = new EngineServer();
        Assert.Equal(StatusCode.Unauthenticated, await FailAsync(new Metadata(), courier: 1));
        Assert.Equal(StatusCode.PermissionDenied, await FailAsync(EngineServer.Courier(1), courier: 2));

        // Expired, but validation forgives five minutes: the stream opens, and closes at once.
        Assert.Equal(StatusCode.Unauthenticated, await FailAsync(EngineServer.Courier(1, TimeSpan.FromSeconds(-30)), courier: 1));

        async Task<StatusCode> FailAsync(Metadata headers, long courier)
        {
            using AsyncClientStreamingCall<PositionReading, ReportSummary> call = engine.Positions.Report(headers, cancellationToken: Token);
            try
            {
                await call.RequestStream.WriteAsync(EngineServer.Reading(courier), Token);
            }
            catch (RpcException)
            {
                // The server may close before the reading leaves. The status comes with the response.
            }

            return (await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync)).StatusCode;
        }
    }

    [Fact]
    public async Task Phone_with_the_wrong_time_is_understood_when_it_says_when_it_sent()
    {
        await using var engine = new EngineServer();
        await engine.PlaceAsync(10, EngineServer.NewOrder());
        PositionReading reading = EngineServer.Reading(1);
        reading.MeasuredAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddHours(-3));
        reading.SentAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddHours(-3).AddSeconds(2));
        PositionReading backwards = reading.Clone();
        backwards.SentAt.Seconds -= 60;
        PositionReading absurd = reading.Clone();
        absurd.SentAt.Seconds = 253_402_300_799; // the last second of the year 9999

        ReportSummary summary = await engine.ReportAsync(backwards, absurd, reading);

        Assert.Equal((1, 2), (summary.Received, summary.Rejected));
        await engine.WaitForOfferAsync(1);
    }

    [Fact]
    public async Task Events_reach_the_file_when_there_is_one()
    {
        string path = Path.GetTempFileName();
        try
        {
            await using (var engine = new EngineServer(eventsFile: path))
            {
                await FullDeliveryAsync(engine);
                while (await CountLinesAsync(path) < 3)
                {
                    await Task.Delay(20, Token);
                }
            }

            List<OfferStatus> statuses = [];
            await foreach (DispatchEvent item in JsonLinesEventReader.ReadAsync(path, Token))
            {
                statuses.Add(item.Offer.Status);
            }

            Assert.Equal([OfferStatus.Pending, OfferStatus.Accepted, OfferStatus.Completed], statuses);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".lock");
        }

        static async Task<int> CountLinesAsync(string path)
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file);
            return (await reader.ReadToEndAsync(Token)).Count(letter => letter == '\n');
        }
    }

    [Fact]
    public async Task Late_answer_is_gone_and_the_order_goes_to_someone_else()
    {
        await using var engine = new EngineServer(
            offers: new OfferOptions { Validity = TimeSpan.FromMilliseconds(300), ExpiryInterval = TimeSpan.FromMilliseconds(50) });
        await engine.PlaceAsync(10, EngineServer.NewOrder());
        await engine.ReportAsync(EngineServer.Reading(courier: 1));
        CourierOfferResponse first = await engine.WaitForOfferAsync(1);

        await engine.ReportAsync(EngineServer.Reading(courier: 2));
        CourierOfferResponse second = await engine.WaitForOfferAsync(2);

        Assert.Equal(10, second.Offer.OrderId);
        Assert.Equal(HttpStatusCode.Gone, (await engine.AnswerAsync(first.Offer.Id, "accept", courier: 1)).Status);
    }

    [Fact]
    public async Task Article_scenario_by_http()
    {
        await using var engine = new EngineServer();
        var request = new ComparisonRequest(
            ["Ana", "Bruno"], [new("pizza", 6), new("burger", 3)], [[2, 4], [3, 12]]);
        using HttpResponseMessage response = await engine.Http.PostAsJsonAsync("/comparisons", request, EngineServer.Json, Token);
        ComparisonResponse[] results = (await response.Content.ReadFromJsonAsync<ComparisonResponse[]>(EngineServer.Json, Token))!;

        Assert.Equal(
            [(DispatchPolicy.Greedy, "Ana", "Bruno", 9.0, 4.0), (DispatchPolicy.Matching, "Bruno", "Ana", 0.0, 2.0)],
            results.Select(result => (
                result.Policy,
                result.Assignments[0].Courier,
                result.Assignments[1].Courier,
                result.FoodWaitMinutes,
                result.CourierWaitMinutes)));
    }

    [Fact]
    public async Task Invalid_input_is_refused_at_the_edge()
    {
        await using var engine = new EngineServer();
        string ready = JsonSerializer.Serialize(DateTimeOffset.UtcNow);
        const string Order = """{"name":"x","readyInMinutes":1}""";
        (string Path, string Body, HttpStatusCode Expected)[] cases =
        [
            ("/orders/1", $$"""{"store":{"latitude":91,"longitude":0},"foodReadyAt":{{ready}}}""", HttpStatusCode.BadRequest),
            ("/orders/1", $$"""{"store":{"longitude":0},"foodReadyAt":{{ready}}}""", HttpStatusCode.BadRequest),
            ("/orders/1", $$"""{"store":null,"foodReadyAt":{{ready}}}""", HttpStatusCode.BadRequest),
            ("/orders/1", """{"store":{"latitude":1,"longitude":0}}""", HttpStatusCode.BadRequest),
            ("/orders/1", """{"store":{"latitude":1,"longitude":0},"foodReadyAt":"0001-01-01T00:00:00Z"}""", HttpStatusCode.BadRequest),
            ("/orders/1", "{", HttpStatusCode.BadRequest),
            ("/comparisons", $$"""{"couriers":["a"],"orders":[{{Order}}],"travelMinutes":[[1,2]]}""", HttpStatusCode.BadRequest),
            ("/comparisons", $$"""{"couriers":["a"],"orders":[{{Order}}],"travelMinutes":[null]}""", HttpStatusCode.BadRequest),
            ("/comparisons", $$"""{"couriers":["a"],"orders":[{{Order}}],"travelMinutes":[[-1]]}""", HttpStatusCode.BadRequest),
            ("/comparisons", """{"couriers":["a"],"orders":[null],"travelMinutes":[[1]]}""", HttpStatusCode.BadRequest),
            ("/comparisons", """{"couriers":["a"],"orders":[{"name":"x","readyInMinutes":9999}],"travelMinutes":[[1]]}""", HttpStatusCode.BadRequest),
            ("/comparisons", """{"couriers":[],"orders":[],"travelMinutes":[]}""", HttpStatusCode.BadRequest),
            ("/comparisons", new string(' ', 300_000), HttpStatusCode.RequestEntityTooLarge),
        ];

        foreach ((string path, string body, HttpStatusCode expected) in cases)
        {
            using var request = new HttpRequestMessage(path == "/comparisons" ? HttpMethod.Post : HttpMethod.Put, path);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            request.Headers.Authorization = new("Bearer", EngineServer.NewToken("store", "pizzeria"));
            using HttpResponseMessage response = await engine.Http.SendAsync(request, Token);

            string answer = await response.Content.ReadAsStringAsync(Token);
            Assert.True(expected == response.StatusCode, $"{body[..Math.Min(90, body.Length)]} -> {response.StatusCode}: {answer}");
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task Excess_requests_are_told_when_to_come_back()
    {
        await using var engine = new EngineServer(api: new ApiOptions { RequestsPerSecond = 1, Burst = 3 });
        List<HttpStatusCode> statuses = [];
        for (int i = 0; i < 6; i++)
        {
            using HttpResponseMessage response = await engine.SendAsync(
                HttpMethod.Get, "/couriers/1/offer", EngineServer.NewToken("courier", "1"));
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
            }
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        Assert.Equal(3, statuses.TakeWhile(status => status == HttpStatusCode.NoContent).Count());

        // The stream of positions does not spend the same budget.
        Assert.Equal(50, (await engine.ReportAsync([.. Enumerable.Range(1, 50).Select(n => EngineServer.Reading(1, n))])).Received);
    }

    [Fact]
    public async Task Position_stream_outgrows_the_http_body_limit_and_counts_bad_readings()
    {
        await using var engine = new EngineServer(api: new ApiOptions { MaxBodyBytes = 1024 });
        PositionReading nowhere = EngineServer.Reading(1);
        nowhere.Latitude = double.NaN;
        PositionReading timeless = EngineServer.Reading(1);
        timeless.MeasuredAt = null;
        PositionReading impossible = EngineServer.Reading(1);
        impossible.MeasuredAt.Seconds = long.MaxValue;

        ReportSummary summary = await engine.ReportAsync(
            [nowhere, timeless, impossible, .. Enumerable.Range(1, 2_000).Select(n => EngineServer.Reading(1, n))]);

        Assert.Equal((2_000, 3), (summary.Received, summary.Rejected));
    }

    [Fact]
    public async Task Open_stream_does_not_hold_the_shutdown_back()
    {
        await using var engine = new EngineServer();
        using AsyncClientStreamingCall<PositionReading, ReportSummary> call = engine.Positions.Report(
            EngineServer.Courier(1), cancellationToken: Token);
        await call.RequestStream.WriteAsync(EngineServer.Reading(1), Token);
        await engine.PlaceAsync(10, EngineServer.NewOrder());
        await engine.WaitForOfferAsync(1); // so the stream is being read

        long start = Stopwatch.GetTimestamp();
        Task stop = engine.Services.GetRequiredService<IHost>().StopAsync(Token);
        RpcException ended = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        await stop;

        Assert.Equal(StatusCode.Unavailable, ended.StatusCode);
        Assert.InRange(Stopwatch.GetElapsedTime(start), TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OpenApi_document_describes_the_contract()
    {
        await using var engine = new EngineServer();
        using JsonDocument document = JsonDocument.Parse(await engine.Http.GetStringAsync("/openapi/v1.json", Token));
        JsonElement latitude = document.RootElement
            .GetProperty("components").GetProperty("schemas").GetProperty("Position").GetProperty("properties").GetProperty("latitude");

        Assert.Equal(
            ["/comparisons", "/couriers/{id}/offer", "/offers/{id}", "/offers/{id}/accept", "/offers/{id}/complete", "/offers/{id}/decline", "/orders/{id}"],
            document.RootElement.GetProperty("paths").EnumerateObject().Select(path => path.Name).Order());
        Assert.True(document.RootElement.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("Bearer", out _));
        Assert.Equal("number", latitude.GetProperty("type").GetString());
        Assert.Equal(90, latitude.GetProperty("maximum").GetDouble());
    }
}
