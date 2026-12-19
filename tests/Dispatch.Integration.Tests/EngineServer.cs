using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dispatch.Adapters.Api;
using Dispatch.Adapters.Api.Grpc;
using Dispatch.Application;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Dispatch.Integration.Tests;

/// <summary>The real host on real Kestrel, on free ports and with short rounds.</summary>
internal sealed class EngineServer : WebApplicationFactory<Program>
{
    public static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public const string StoreName = "pizzeria";

    private static readonly Position Store = new(-23.55, -46.63);
    private static readonly byte[] SigningKey = [.. Enumerable.Range(1, 32).Select(value => (byte)value)]; // test only

    private readonly string? _connectionString;
    private readonly string? _eventsFile;
    private readonly string? _otlpEndpoint;
    private readonly OfferOptions _offers;
    private readonly ApiOptions _api;
    private readonly GrpcChannel _channel;

    public EngineServer(
        string? connectionString = null, OfferOptions? offers = null, ApiOptions? api = null, string? eventsFile = null, string? otlpEndpoint = null)
    {
        _otlpEndpoint = otlpEndpoint;
        _eventsFile = eventsFile;
        _connectionString = connectionString;
        _offers = offers ?? new OfferOptions();
        _api = api ?? new ApiOptions { RequestsPerSecond = 10_000, Burst = 10_000 };
        UseKestrel();
        StartServer();

        // In configuration order: alphabetical, so gRPC comes first.
        string[] addresses = [.. Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses];
        Http = new HttpClient { BaseAddress = new Uri(addresses[1]) };
        _channel = GrpcChannel.ForAddress(addresses[0]);
        Positions = new Positions.PositionsClient(_channel);
    }

    public HttpClient Http { get; }

    public Positions.PositionsClient Positions { get; }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static OrderRequest NewOrder() =>
        new(Store, DateTimeOffset.UtcNow.AddMinutes(1));

    public static PositionReading Reading(long courier, long sequence = 1) => new()
    {
        CourierId = courier,
        Session = 1,
        Sequence = sequence,
        Latitude = Store.Latitude,
        Longitude = Store.Longitude,
        MeasuredAt = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
    };

    public static string NewToken(string role, string subject, TimeSpan? validity = null, byte[]? key = null) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "tests",
            Audience = "dispatch",
            Claims = new Dictionary<string, object> { ["sub"] = subject, ["role"] = role },
            NotBefore = DateTime.UtcNow.AddHours(-1),
            Expires = DateTime.UtcNow + (validity ?? TimeSpan.FromMinutes(10)),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key ?? SigningKey), SecurityAlgorithms.HmacSha256),
        });

    public static Metadata Courier(long id, TimeSpan? validity = null) =>
        new() { { "Authorization", "Bearer " + NewToken("courier", $"{id}", validity) } };

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        request.Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: Json);
        return await Http.SendAsync(request, Token);
    }

    public async Task<ReportSummary> ReportAsync(params PositionReading[] readings)
    {
        using AsyncClientStreamingCall<PositionReading, ReportSummary> call =
            Positions.Report(Courier(readings[0].CourierId), cancellationToken: Token);
        foreach (PositionReading reading in readings)
        {
            await call.RequestStream.WriteAsync(reading, Token);
        }

        await call.RequestStream.CompleteAsync();
        return await call.ResponseAsync;
    }

    public async Task<HttpStatusCode> PlaceAsync(long id, OrderRequest order, string store = StoreName)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Put, $"/orders/{id}", NewToken("store", store), order);
        return response.StatusCode;
    }

    public async Task<HttpStatusCode> CancelAsync(long id, string store = StoreName)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Delete, $"/orders/{id}", NewToken("store", store));
        return response.StatusCode;
    }

    /// <summary>Asks like a phone would, until there is something to do.</summary>
    public async Task<CourierOfferResponse> WaitForOfferAsync(long courier)
    {
        while (true)
        {
            if (await FindOfferAsync(courier) is { } offer)
            {
                return offer;
            }

            await Task.Delay(20, Token);
        }
    }

    public async Task<CourierOfferResponse?> FindOfferAsync(long courier)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Get, $"/couriers/{courier}/offer", NewToken("courier", $"{courier}"));
        return response.StatusCode == HttpStatusCode.NoContent
            ? null
            : await response.Content.ReadFromJsonAsync<CourierOfferResponse>(Json, Token);
    }

    public async Task<(HttpStatusCode Status, OfferResponse? Offer)> AnswerAsync(
        Guid offer, string action, long courier, int version = 1)
    {
        string token = NewToken("courier", $"{courier}");
        using HttpResponseMessage response = action.Length == 0
            ? await SendAsync(HttpMethod.Get, $"/offers/{offer}", token)
            : await SendAsync(HttpMethod.Post, $"/offers/{offer}/{action}", token, new AnswerRequest(version));
        return (response.StatusCode, response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<OfferResponse>(Json, Token)
            : null);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Kestrel:Endpoints:Http:Url", "http://127.0.0.1:0");
        builder.UseSetting("Kestrel:Endpoints:Grpc:Url", "http://127.0.0.1:0");
        builder.UseSetting("Authentication:Schemes:Bearer:ValidIssuer", "tests");
        builder.UseSetting("Authentication:Schemes:Bearer:ValidAudiences:0", "dispatch");
        builder.UseSetting("Authentication:Schemes:Bearer:SigningKeys:0:Issuer", "tests");
        builder.UseSetting("Authentication:Schemes:Bearer:SigningKeys:0:Value", Convert.ToBase64String(SigningKey));
        builder.UseSetting("ConnectionStrings:Dispatch", _connectionString ?? "");
        builder.UseSetting("Events:File", _eventsFile ?? "");
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", _otlpEndpoint ?? "");
        builder.UseSetting("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf");
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(new RoundOptions { Interval = TimeSpan.FromMilliseconds(50) });
            services.AddSingleton(_offers);
            services.AddSingleton(_api);
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Http?.Dispose();
            _channel?.Dispose();
        }

        base.Dispose(disposing);
    }
}
