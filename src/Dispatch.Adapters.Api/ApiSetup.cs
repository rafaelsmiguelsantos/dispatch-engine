using System.Text.Json.Serialization;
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
        services.AddHealthChecks();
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
        services.AddSingleton<RequestLimiter>();
        return services;
    }

    public static void UseDispatchApi(this WebApplication app)
    {
        app.UseExceptionHandler(); // failures leave as problem details, without a stack trace
        app.UseStatusCodePages();
        RequestLimiter limiter = app.Services.GetRequiredService<RequestLimiter>();
        app.Use(next => context => limiter.InvokeAsync(context, next));

        RouteGroupBuilder http = app.MapGroup("")
            .WithMetadata(new RateLimited())
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
        Endpoints.Map(http);
        app.MapOpenApi();

        // The server only listens after the migrations and the recovery, so answering means ready.
        app.MapHealthChecks("/health");

        // Not rate limited: a stream is a single request, and the bounded queue already holds it back.
        app.MapGrpcService<PositionsService>();
    }
}
