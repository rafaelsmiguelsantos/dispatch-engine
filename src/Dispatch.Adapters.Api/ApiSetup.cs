using System.Globalization;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dispatch.Adapters.Api;

/// <summary>Everything the host needs to expose the engine over HTTP and gRPC.</summary>
public static class ApiSetup
{
    public static IServiceCollection AddDispatchApi(this IServiceCollection services)
    {
        services.TryAddSingleton(new ApiOptions());
        services.AddGrpc(options => options.MaxReceiveMessageSize = 4 * 1024); // a reading has about 60 bytes
        services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "Dispatch Engine";
            document.Info.Version = "v1";
            return Task.CompletedTask;
        }));
        services.AddValidation();
        services.AddProblemDetails();
        services.ConfigureHttpJsonOptions(options =>
        {
            // Without these two, a missing latitude would silently become zero.
            options.SerializerOptions.RespectRequiredConstructorParameters = true;
            options.SerializerOptions.RespectNullableAnnotations = true;
            options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
        // gRPC streams are exempt: the gRPC layer lifts this limit for them.
        services.AddOptions<KestrelServerOptions>().Configure<ApiOptions>(
            (kestrel, options) => kestrel.Limits.MaxRequestBodySize = options.MaxBodyBytes);
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan wait))
                {
                    context.HttpContext.Response.Headers.RetryAfter =
                        Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                }

                return ValueTask.CompletedTask;
            };

            // One bucket per address. The limiter discards idle buckets on its own.
            limiter.AddPolicy(nameof(ApiOptions.RequestsPerSecond), context =>
            {
                ApiOptions options = context.RequestServices.GetRequiredService<ApiOptions>();
                return RateLimitPartition.GetTokenBucketLimiter(
                    context.Connection.RemoteIpAddress,
                    _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = options.Burst,
                        TokensPerPeriod = options.RequestsPerSecond,
                        ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                    });
            });
        });
        return services;
    }

    public static void UseDispatchApi(this WebApplication app)
    {
        app.UseExceptionHandler(); // failures leave as problem details, without a stack trace
        app.UseStatusCodePages();
        app.UseRateLimiter();

        RouteGroupBuilder http = app.MapGroup("")
            .RequireRateLimiting(nameof(ApiOptions.RequestsPerSecond))
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
        Endpoints.Map(http);
        app.MapOpenApi();

        // Not rate limited: a stream is a single request, and the bounded queue already holds it back.
        app.MapGrpcService<PositionsService>();
    }
}
