using Dispatch.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace Dispatch.Adapters.Telemetry;

public static class TelemetrySetup
{
    /// <summary>
    /// Measures the rounds and the events around the given listener and publisher. Nothing leaves the
    /// process unless the standard OTEL_EXPORTER_OTLP_ENDPOINT says where to.
    /// </summary>
    public static IServiceCollection AddDispatchTelemetry<TListener, TPublisher>(
        this IServiceCollection services, IConfiguration configuration)
        where TListener : class, IRoundListener
        where TPublisher : class, IEventPublisher
    {
        services.AddSingleton<EngineMetrics>();
        services.AddSingleton<IRoundListener>(provider => new MeteredRoundListener(
            provider.GetRequiredService<TListener>(), provider.GetRequiredService<EngineMetrics>()));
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
