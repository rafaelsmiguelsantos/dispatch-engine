using Dispatch.Application;
using Dispatch.Domain;
using Microsoft.Extensions.Logging;

namespace Dispatch.Host;

/// <summary>Publishes to the log. Milestone 5 adds the file the simulator reads.</summary>
internal sealed partial class LoggingEventPublisher(ILogger<LoggingEventPublisher> logger) : IEventPublisher
{
    public ValueTask PublishAsync(IReadOnlyList<DispatchEvent> events, CancellationToken cancellationToken)
    {
        foreach (DispatchEvent item in events)
        {
            LogEvent(item.Offer.Status, item.Offer.Id.Value, item.Offer.Order.Value, item.Offer.Courier.Value, item.OccurredAt);
        }

        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message =
        "Offer {Status}: {OfferId}, order {OrderId}, courier {CourierId}, at {OccurredAt:O}")]
    private partial void LogEvent(OfferStatus status, Guid offerId, long orderId, long courierId, DateTimeOffset occurredAt);
}
