using Dispatch.Adapters.Api.Grpc;
using Dispatch.Application;
using Dispatch.Domain;
using global::Grpc.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Dispatch.Adapters.Api;

/// <summary>Input adapter: turns the gRPC stream into updates on the ingestion queue.</summary>
internal sealed class PositionsService(PositionIngestion ingestion, TimeProvider clock, IHostApplicationLifetime lifetime)
    : Positions.PositionsBase
{
    public override async Task<ReportSummary> Report(
        IAsyncStreamReader<PositionReading> requestStream, ServerCallContext context)
    {
        HttpContext http = context.GetHttpContext();
        CourierId courier = http.User.Id();

        // A courier's stream stays open for hours, longer than the token that opened it. It ends with the
        // token, and with the server: otherwise it would hold the shutdown back.
        using CancellationTokenSource expired = await ExpiryAsync(http).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(
            context.CancellationToken, lifetime.ApplicationStopping, expired.Token);
        var summary = new ReportSummary();
        try
        {
            while (await requestStream.MoveNext(stop.Token).ConfigureAwait(false))
            {
                if (requestStream.Current.CourierId != courier.Value)
                {
                    throw new RpcException(new Status(StatusCode.PermissionDenied, "A courier only reports their own position."));
                }

                if (TryRead(requestStream.Current, clock.GetUtcNow(), out PositionUpdate update))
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
        catch (Exception exception) when (
            expired.IsCancellationRequested && exception is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "The token expired. Reconnect with a new one."));
        }

        return summary;
    }

    private async Task<CancellationTokenSource> ExpiryAsync(HttpContext http)
    {
        AuthenticateResult token = await http.AuthenticateAsync().ConfigureAwait(false);
        TimeSpan left = (token.Properties?.ExpiresUtc ?? DateTimeOffset.MaxValue) - clock.GetUtcNow();

        // The timer takes at most 49 days; zero or less has to end it at once.
        return new CancellationTokenSource(TimeSpan.FromTicks(Math.Clamp(left.Ticks, 1, TimeSpan.TicksPerDay)), clock);
    }

    private static bool TryRead(PositionReading reading, DateTimeOffset now, out PositionUpdate update)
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
            if (reading.SentAt is not null)
            {
                // Both times come from the phone, so its error cancels out and only the age remains.
                TimeSpan age = reading.SentAt.ToDateTimeOffset() - measuredAt;
                if (age < TimeSpan.Zero || age > now - DateTimeOffset.MinValue)
                {
                    return false;
                }

                measuredAt = now - age;
            }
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
