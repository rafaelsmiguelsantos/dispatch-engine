using System.Text.Json;
using System.Text.Json.Serialization;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Adapters.JsonLines;

/// <summary>One line of the file: flat, so that any tool can read it without knowing the engine.</summary>
internal sealed record EventLine(
    long Id,
    DateTimeOffset OccurredAt,
    OfferStatus Status,
    Guid OfferId,
    int Version,
    long OrderId,
    long CourierId,
    DateTimeOffset ExpiresAt)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static EventLine From(DispatchEvent item) => new(
        item.Id,
        item.OccurredAt,
        item.Offer.Status,
        item.Offer.Id.Value,
        item.Offer.Version,
        item.Offer.Order.Value,
        item.Offer.Courier.Value,
        item.Offer.ExpiresAt);

    public DispatchEvent ToEvent() => new(
        Id,
        new Offer(new OfferId(OfferId), new OrderId(OrderId), new CourierId(CourierId), ExpiresAt, Status, Version),
        OccurredAt);
}
