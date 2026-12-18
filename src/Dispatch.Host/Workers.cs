using Dispatch.Adapters.Postgres;
using Dispatch.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dispatch.Host;

// Thin shells: the loops live in Application and know nothing about the generic host.
// Hosted services start in registration order, so the first two finish before any loop begins.

internal sealed class DatabaseMigration(DatabaseMigrator migrator) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => migrator.MigrateAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class StateRecovery(OfferService offers) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => offers.RecoverAsync(cancellationToken).AsTask();

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class PositionIngestionWorker(PositionIngestion ingestion) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => ingestion.RunAsync(stoppingToken);
}

internal sealed class RoundSchedulerWorker(RoundScheduler scheduler) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => scheduler.RunAsync(stoppingToken);
}

internal sealed partial class OfferExpiryWorker(
    OfferService offers, OfferOptions options, TimeProvider clock, ILogger<OfferExpiryWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => PeriodicLoop.RunAsync(
        options.ExpiryInterval, clock, token => offers.ExpireAsync(token).AsTask(), LogFailed, stoppingToken);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not expire offers; trying again")]
    private partial void LogFailed(Exception exception);
}

internal sealed partial class EventRelayWorker(
    EventRelay relay, TimeProvider clock, ILogger<EventRelayWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => PeriodicLoop.RunAsync(
        Interval, clock, token => relay.RunOnceAsync(token).AsTask(), LogFailed, stoppingToken);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not publish events; trying again")]
    private partial void LogFailed(Exception exception);
}
