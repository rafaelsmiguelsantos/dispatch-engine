namespace Dispatch.Application;

/// <summary>
/// Use case: takes events from the outbox to the publisher. It marks them only after publishing, so
/// a crash in between repeats events instead of losing them.
/// </summary>
public sealed class EventRelay(IEventLog log, IEventPublisher publisher, TimeProvider clock, int batchSize = 100)
{
    /// <summary>Publishes everything waiting, in batches. Returns how many events went out.</summary>
    public async ValueTask<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        int published = 0;
        while (true)
        {
            IReadOnlyList<DispatchEvent> events =
                await log.ReadUnpublishedAsync(batchSize, cancellationToken).ConfigureAwait(false);
            if (events.Count > 0)
            {
                await publisher.PublishAsync(events, cancellationToken).ConfigureAwait(false);
                await log.MarkPublishedAsync(events, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                published += events.Count;
            }

            if (events.Count < batchSize)
            {
                return published;
            }
        }
    }
}
