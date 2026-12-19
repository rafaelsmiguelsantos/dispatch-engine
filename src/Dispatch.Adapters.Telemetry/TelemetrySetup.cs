using System.Diagnostics.Metrics;
using Dispatch.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace Dispatch.Adapters.Telemetry;

public static class TelemetrySetup
{
    /// <summary>
    /// Measures positions, rounds and events around the given implementations. Nothing leaves the process
    /// unless the standard OTEL_EXPORTER_OTLP_ENDPOINT says where to.
    /// </summary>
    public static IServiceCollection AddDispatchTelemetry<TPositions, TListener, TTravelTimes, TPublisher>(
        this IServiceCollection services, IConfiguration configuration)
        where TPositions : class, IPositionStore
        where TListener : class, IRoundListener
        where TTravelTimes : class, ITravelTimeListener
        where TPublisher : class, IEventPublisher
    {
        services.AddSingleton<EngineMetrics>();
        services.AddSingleton<IPositionStore>(provider => new MeteredPositionStore(
            provider.GetRequiredService<TPositions>(), provider.GetRequiredService<IMeterFactory>()));
        services.AddSingleton<IRoundListener>(provider => new MeteredRoundListener(
            provider.GetRequiredService<TListener>(), provider.GetRequiredService<EngineMetrics>()));
        services.AddSingleton<ITravelTimeListener>(provider => new MeteredTravelTimeListener(
            provider.GetRequiredService<TTravelTimes>(), provider.GetRequiredService<EngineMetrics>()));
        services.AddSingleton<IEventPublisher>(provider => new MeteredEventPublisher(
            provider.GetRequiredService<TPublisher>(), provider.GetRequiredService<EngineMetrics>()));

        if (!string.IsNullOrEmpty(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            // The last three come with .NET and Npgsql: no instrumentation package is needed.
            services.AddOpenTelemetry()
                .WithMetrics(metrics => metrics.AddMeter(
                    EngineMetrics.MeterName, "Microsoft.AspNetCore.Hosting", "System.Runtime", "Npgsql"))
                .UseOtlpExporter();
        }

        return services;
    }
}
