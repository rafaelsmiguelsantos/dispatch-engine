using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;

namespace Dispatch.Adapters.Api;

/// <summary>
/// One token bucket per address. Idle buckets are discarded on their own. It replaces the ASP.NET
/// middleware, which never disposes its limiter: the timer inside kept the whole host in memory
/// after shutdown. This one belongs to the container, which disposes it.
/// </summary>
internal sealed class RequestLimiter(ApiOptions options) : IDisposable
{
    private readonly PartitionedRateLimiter<HttpContext> _limiter = PartitionedRateLimiter.Create<HttpContext, IPAddress>(
        context => RateLimitPartition.GetTokenBucketLimiter(
            context.Connection.RemoteIpAddress ?? IPAddress.None,
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = options.Burst,
                TokensPerPeriod = options.RequestsPerSecond,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            }));

    /// <summary>Runs before the body is read, so a refused request costs almost nothing.</summary>
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<RateLimited>() is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        using RateLimitLease lease = _limiter.AttemptAcquire(context);
        if (lease.IsAcquired)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        if (lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan wait))
        {
            context.Response.Headers.RetryAfter = Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }
    }

    public void Dispose() => _limiter.Dispose();
}

/// <summary>Marks the endpoints that count against the limit.</summary>
internal sealed class RateLimited;
