namespace Dispatch.Application;

public sealed record OfferOptions
{
    /// <summary>How long a courier has to answer.</summary>
    public TimeSpan Validity { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often late offers are expired.</summary>
    public TimeSpan ExpiryInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Extra time the order and the courier stay out of the rounds after the deadline, for the
    /// expiry to be recorded first. If it never is, they come back on their own.
    /// </summary>
    public TimeSpan HoldGrace { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>A courier who declines or ignores an order is not asked again about it for this long.</summary>
    public TimeSpan RefusalCooldown { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long an accepted order has to be delivered. Past it, without news, the offer is closed as
    /// unconfirmed and the courier comes back.
    /// </summary>
    public TimeSpan MaxDelivery { get; init; } = TimeSpan.FromHours(2);
}
