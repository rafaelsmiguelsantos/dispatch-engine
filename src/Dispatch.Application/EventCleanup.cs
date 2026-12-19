namespace Dispatch.Application;

public sealed record EventCleanupOptions
{
    /// <summary>How long an event stays in the outbox after it was published, for whoever investigates a problem.</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromDays(7);

    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Events per statement. Small batches keep each one short, so nobody waits for the cleanup.</summary>
    public int BatchSize { get; init; } = 1000;
}

/// <summary>Use case: keeps the outbox from growing forever. An event not published yet is never deleted.</summary>
public sealed class EventCleanup(IEventLog log, TimeProvider clock, EventCleanupOptions options)
{
    /// <summary>Deletes everything past the retention. Returns how many events.</summary>
    public async ValueTask<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset before = clock.GetUtcNow() - options.Retention;
        int total = 0;
        while (true)
        {
            int deleted = await log.DeletePublishedAsync(before, options.BatchSize, cancellationToken).ConfigureAwait(false);
            total += deleted;
            if (deleted < options.BatchSize)
            {
                return total;
            }
        }
    }
}
