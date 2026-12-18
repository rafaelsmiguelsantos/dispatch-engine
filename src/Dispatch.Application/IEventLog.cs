using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>An offer reached a new state. The pair (offer id, version) identifies the event for good.</summary>
public readonly record struct DispatchEvent(long Id, Offer Offer, DateTimeOffset OccurredAt);

/// <summary>Output port: the outbox. Events get here in the same transaction as the change they describe.</summary>
public interface IEventLog
{
    /// <summary>The oldest events not published yet.</summary>
    ValueTask<IReadOnlyList<DispatchEvent>> ReadUnpublishedAsync(int max, CancellationToken cancellationToken);

    ValueTask MarkPublishedAsync(
        IReadOnlyList<DispatchEvent> events, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Output port: the outside world. It may receive the same event twice.</summary>
public interface IEventPublisher
{
    ValueTask PublishAsync(IReadOnlyList<DispatchEvent> events, CancellationToken cancellationToken);
}
