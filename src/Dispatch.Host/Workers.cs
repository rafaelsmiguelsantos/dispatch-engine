using Dispatch.Application;
using Microsoft.Extensions.Hosting;

namespace Dispatch.Host;

// Thin shells: the loops live in Application and know nothing about the generic host.
internal sealed class PositionIngestionWorker(PositionIngestion ingestion) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => ingestion.RunAsync(stoppingToken);
}

internal sealed class RoundSchedulerWorker(RoundScheduler scheduler) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => scheduler.RunAsync(stoppingToken);
}
