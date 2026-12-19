using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Dispatch.Integration.Tests;

public sealed class TelemetryExportTests
{
    /// <summary>A stand-in collector: proves that the metrics leave the process, at the latest on shutdown.</summary>
    [Fact]
    public async Task Metrics_reach_the_configured_collector()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var bodies = new ConcurrentQueue<string>();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();

        // The settings file in this folder belongs to the engine and brings its ports.
        foreach (JsonConfigurationSource source in builder.Configuration.Sources.OfType<JsonConfigurationSource>().ToArray())
        {
            builder.Configuration.Sources.Remove(source);
        }

        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication collector = builder.Build();
        collector.MapPost("/otlp/v1/metrics", async (HttpRequest request) =>
        {
            // Names travel as plain text inside the protobuf message.
            using var reader = new StreamReader(request.Body, Encoding.Latin1);
            bodies.Enqueue(await reader.ReadToEndAsync(token));
        });
        await collector.StartAsync(token);

        await using (var engine = new EngineServer(otlpEndpoint: $"{collector.Urls.Single()}/otlp"))
        {
            await ApiTests.FullDeliveryAsync(engine);
            Assert.Equal(HttpStatusCode.OK, (await engine.Http.GetAsync("/health", token)).StatusCode);
        }

        string sent = string.Concat(bodies);
        Assert.Contains("dispatch.round.duration", sent, StringComparison.Ordinal);
        Assert.Contains("dispatch.orders.pending", sent, StringComparison.Ordinal);
        Assert.Contains("http.server.request.duration", sent, StringComparison.Ordinal);
        Assert.Contains("dotnet.gc.", sent, StringComparison.Ordinal);
    }
}
