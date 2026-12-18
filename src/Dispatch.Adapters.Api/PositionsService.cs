using Dispatch.Adapters.Api.Grpc;
using Dispatch.Application;
using Dispatch.Domain;
using global::Grpc.Core;
using Microsoft.Extensions.Hosting;

namespace Dispatch.Adapters.Api;

/// <summary>Input adapter: turns the gRPC stream into updates on the ingestion queue.</summary>
internal sealed class PositionsService(PositionIngestion ingestion, IHostApplicationLifetime lifetime)
    : Positions.PositionsBase
{
    public override async Task<ReportSummary> Report(
        IAsyncStreamReader<PositionReading> requestStream, ServerCallContext context)
    {
        // A courier's stream stays open for hours. Without this, it would hold the shutdown back.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(
            context.CancellationToken, lifetime.ApplicationStopping);
        var summary = new ReportSummary();
        try
        {
            while (await requestStream.MoveNext(stop.Token).ConfigureAwait(false))
            {
                if (TryRead(requestStream.Current, out PositionUpdate update))
                {
                    // Waits when the queue is full, so nothing else is read from the network.
                    await ingestion.EnqueueAsync(update, stop.Token).ConfigureAwait(false);
                    summary.Received++;
                }
                else
                {
                    summary.Rejected++;
                }
            }
        }
        catch (Exception exception) when (
            lifetime.ApplicationStopping.IsCancellationRequested && exception is OperationCanceledException or RpcException)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The server is shutting down. Reconnect."));
        }

        return summary;
    }

    private static bool TryRead(PositionReading reading, out PositionUpdate update)
    {
        update = default;
        var position = new GeoPoint(reading.Latitude, reading.Longitude);
        if (!position.IsValid || reading.MeasuredAt is null)
        {
            return false;
        }

        DateTimeOffset measuredAt;
        try
        {
            measuredAt = reading.MeasuredAt.ToDateTimeOffset();
        }
        catch (InvalidOperationException) // outside the years 1 to 9999
        {
            return false;
        }

        update = new PositionUpdate(
            new CourierId(reading.CourierId), reading.Session, reading.Sequence, position, measuredAt);
        return true;
    }
}
