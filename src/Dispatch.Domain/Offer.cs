namespace Dispatch.Domain;

public readonly record struct OfferId(Guid Value);

/// <summary>The numbers are persisted: never renumber, only append.</summary>
public enum OfferStatus
{
    /// <summary>Waiting for the courier's answer.</summary>
    Pending = 0,

    /// <summary>The courier took the order. An accepted offer is the assignment.</summary>
    Accepted = 1,

    Declined = 2,

    Expired = 3,

    /// <summary>The order was delivered and the courier is free again.</summary>
    Completed = 4,
}

public enum OfferOutcome
{
    /// <summary>The offer is in the requested state, whether it got there now or on an earlier call.</summary>
    Ok,

    /// <summary>The answer came after the deadline.</summary>
    Expired,

    /// <summary>The offer is in another state or the caller saw an older version of it.</summary>
    Conflict,

    /// <summary>There is no such offer for this courier.</summary>
    NotFound,
}

/// <summary>Answer to a request on an offer, with the offer as it is after the request.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Offer">The offer after the request. Default when not found.</param>
/// <param name="Changed">False when nothing had to be done, such as in a repeated request.</param>
public readonly record struct OfferResult(OfferOutcome Outcome, Offer Offer, bool Changed)
{
    public static OfferResult NotFound => new(OfferOutcome.NotFound, default, Changed: false);
}

/// <summary>
/// A proposal to one courier for one order. Immutable: each request returns the next state, and
/// whoever stores it decides whether that state still applies.
/// </summary>
/// <remarks>
/// <code>
/// Pending --accept--> Accepted --complete--> Completed
///    |------decline-> Declined
///    '------expire--> Expired
/// </code>
/// </remarks>
public readonly record struct Offer(
    OfferId Id,
    OrderId Order,
    CourierId Courier,
    DateTimeOffset ExpiresAt,
    OfferStatus Status = OfferStatus.Pending,
    int Version = 1)
{
    /// <summary>Repeating an accept returns the same result as the first one.</summary>
    public OfferResult Accept(CourierId courier, int version, DateTimeOffset now) =>
        Status is OfferStatus.Completed && courier == Courier
            ? Unchanged(OfferOutcome.Ok) // accepted earlier and already delivered
            : Answer(OfferStatus.Accepted, courier, version, now);

    public OfferResult Decline(CourierId courier, int version, DateTimeOffset now) =>
        Answer(OfferStatus.Declined, courier, version, now);

    /// <summary>Closes the assignment: the order was delivered.</summary>
    public OfferResult Complete(CourierId courier)
    {
        if (courier != Courier)
        {
            return OfferResult.NotFound;
        }

        return Status switch
        {
            OfferStatus.Accepted => MoveTo(OfferStatus.Completed),
            OfferStatus.Completed => Unchanged(OfferOutcome.Ok),
            _ => Unchanged(OfferOutcome.Conflict),
        };
    }

    /// <summary>Expires the offer if its deadline passed without an answer.</summary>
    public OfferResult Expire(DateTimeOffset now) =>
        Status == OfferStatus.Pending && now >= ExpiresAt
            ? MoveTo(OfferStatus.Expired)
            : Unchanged(Status == OfferStatus.Expired ? OfferOutcome.Ok : OfferOutcome.Conflict);

    private OfferResult Answer(OfferStatus answer, CourierId courier, int version, DateTimeOffset now)
    {
        // Another courier learns nothing about an offer that is not theirs.
        if (courier != Courier)
        {
            return OfferResult.NotFound;
        }

        if (Status == answer)
        {
            return Unchanged(OfferOutcome.Ok);
        }

        // The deadline counts even when nobody has marked the offer as expired yet.
        if (Status == OfferStatus.Expired || (Status == OfferStatus.Pending && now >= ExpiresAt))
        {
            return Unchanged(OfferOutcome.Expired);
        }

        return Status == OfferStatus.Pending && version == Version
            ? MoveTo(answer)
            : Unchanged(OfferOutcome.Conflict);
    }

    private OfferResult MoveTo(OfferStatus status) =>
        new(OfferOutcome.Ok, this with { Status = status, Version = Version + 1 }, Changed: true);

    private OfferResult Unchanged(OfferOutcome outcome) => new(outcome, this, Changed: false);
}
