namespace Dispatch.Adapters.InMemory;

public sealed record OfferStoreLimits
{
    /// <summary>Most orders held, counting the delivered ones still remembered.</summary>
    public int MaxOrders { get; init; } = 20_000;

    /// <summary>Closed offers remembered, so that a repeated request gets the same answer.</summary>
    public int MaxClosedOffers { get; init; } = 10_000;

    /// <summary>Events waiting for publication. Beyond this, changes fail instead of losing events.</summary>
    public int MaxUnpublishedEvents { get; init; } = 50_000;
}
