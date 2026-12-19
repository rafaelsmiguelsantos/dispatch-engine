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

/// <summary>
/// Nothing after this starts until it is this engine's turn: not the migrations, not the rounds, not the
/// ports. So a load balancer finds only the active engine, by trying to connect.
/// </summary>
internal sealed partial class Turn(EngineLock engineLock, IHostApplicationLifetime lifetime, ILogger<Turn> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await engineLock.AcquireAsync(
            reason =>
            {
                if (reason is null)
                {
                    LogWaiting();
                }
                else
                {
                    LogUnreachable(reason.Message);
                }
            },
            cancellationToken).ConfigureAwait(false);
        LogActive();
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await engineLock.HoldAsync(stoppingToken).ConfigureAwait(false);

        // Starting over is the simplest way to forget everything. Whoever supervises the process restarts
        // it, and it comes back as the one that waits.
        LogLost();
        Environment.ExitCode = 1;
        lifetime.StopApplication();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Another engine is active. Waiting to take over")]
    private partial void LogWaiting();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not reach the database; trying again: {Reason}")]
    private partial void LogUnreachable(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "This engine is the active one")]
    private partial void LogActive();

    [LoggerMessage(Level = LogLevel.Critical, Message = "Another engine took over. Stopping")]
    private partial void LogLost();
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

internal sealed partial class EventCleanupWorker(
    EventCleanup cleanup, EventCleanupOptions options, TimeProvider clock, ILogger<EventCleanupWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => PeriodicLoop.RunAsync(
        options.Interval, clock, token => cleanup.RunOnceAsync(token).AsTask(), LogFailed, stoppingToken);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not clean the outbox; trying again later")]
    private partial void LogFailed(Exception exception);
}

/// <summary>Says out loud when the system clock jumps. The engine absorbs it, but someone should fix the clock.</summary>
internal sealed partial class ClockWatcher(SteadyClock clock, ILogger<ClockWatcher> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Tolerated = TimeSpan.FromSeconds(1);

    private bool _warned;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        PeriodicLoop.RunAsync(Interval, clock, Check, exception => LogFailed(exception), stoppingToken);

    private Task Check(CancellationToken cancellationToken)
    {
        TimeSpan drift = clock.Drift;
        bool wrong = drift.Duration() > Tolerated;
        if (wrong && !_warned)
        {
            LogJumped(drift.TotalSeconds);
        }

        _warned = wrong; // once per episode, not every ten seconds
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "The system clock jumped {Seconds:F1} s. The engine is following it slowly; check the time synchronization")]
    private partial void LogJumped(double seconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not check the clock")]
    private partial void LogFailed(Exception exception);
}
