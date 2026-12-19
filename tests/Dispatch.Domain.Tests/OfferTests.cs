using FsCheck.Xunit;
using Xunit;

namespace Dispatch.Domain.Tests;

public sealed class OfferTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
    private static readonly CourierId Ana = new(1);
    private static readonly CourierId Bruno = new(2);
    private static readonly Offer Pending = new(new OfferId(Guid.NewGuid()), new OrderId(10), Ana, Now.AddSeconds(30));
    private static readonly DateTimeOffset DeliverBy = Now.AddSeconds(50);

    [Fact]
    public void Accept_within_the_deadline_creates_the_assignment()
    {
        OfferResult result = Pending.Accept(Ana, version: 1, Now.AddSeconds(29), DeliverBy);

        Assert.Equal((OfferOutcome.Ok, true), (result.Outcome, result.Changed));
        Assert.Equal(Pending with { Status = OfferStatus.Accepted, Version = 2, ExpiresAt = DeliverBy }, result.Offer);
    }

    [Fact]
    public void Repeated_accept_returns_the_same_result_even_after_the_deadline()
    {
        OfferResult first = Pending.Accept(Ana, 1, Now, DeliverBy);
        OfferResult repeated = first.Offer.Accept(Ana, 1, Now.AddHours(1), DeliverBy);

        Assert.Equal(first with { Changed = false }, repeated);
        Assert.Equal(OfferOutcome.Ok, first.Offer.Complete(Ana).Offer.Accept(Ana, 1, Now, DeliverBy).Outcome);
    }

    [Fact]
    public void Deadline_itself_is_already_too_late_even_before_anyone_marks_it()
    {
        Assert.Equal(OfferOutcome.Expired, Pending.Accept(Ana, 1, Pending.ExpiresAt, DeliverBy).Outcome);
        Assert.Equal(OfferOutcome.Expired, Pending.Expire(Pending.ExpiresAt).Offer.Accept(Ana, 1, Now, DeliverBy).Outcome);
        Assert.False(Pending.Expire(Pending.ExpiresAt.AddTicks(-1)).Changed);
    }

    [Fact]
    public void Old_version_conflicts()
    {
        Offer reissued = Pending with { Version = 2 };

        Assert.Equal(OfferOutcome.Conflict, reissued.Accept(Ana, 1, Now, DeliverBy).Outcome);
        Assert.Equal(OfferOutcome.Ok, reissued.Accept(Ana, 2, Now, DeliverBy).Outcome);
    }

    [Fact]
    public void Another_courier_finds_nothing()
    {
        Assert.Equal(OfferResult.NotFound, Pending.Accept(Bruno, 1, Now, DeliverBy));
        Assert.Equal(OfferResult.NotFound, Pending.Decline(Bruno, 1, Now));
        Assert.Equal(OfferResult.NotFound, Pending.Accept(Ana, 1, Now, DeliverBy).Offer.Complete(Bruno));
    }

    [Fact]
    public void Only_an_accepted_offer_can_be_completed()
    {
        Assert.Equal(OfferOutcome.Conflict, Pending.Complete(Ana).Outcome);
        Assert.Equal(OfferOutcome.Conflict, Pending.Decline(Ana, 1, Now).Offer.Complete(Ana).Outcome);
        Assert.Equal(OfferStatus.Completed, Pending.Accept(Ana, 1, Now, DeliverBy).Offer.Complete(Ana).Offer.Status);
    }

    [Fact]
    public void Delivery_nobody_reported_is_closed_at_its_deadline_and_can_still_be_confirmed()
    {
        Offer accepted = Pending.Accept(Ana, 1, Now, DeliverBy).Offer;
        Assert.False(accepted.Expire(DeliverBy.AddTicks(-1)).Changed);

        Offer unconfirmed = accepted.Expire(DeliverBy).Offer;
        Assert.Equal(OfferStatus.Unconfirmed, unconfirmed.Status);
        Assert.Equal(OfferOutcome.Ok, unconfirmed.Accept(Ana, 1, Now, DeliverBy).Outcome);
        Assert.Equal(OfferStatus.Completed, unconfirmed.Complete(Ana).Offer.Status);
    }

    [Fact]
    public void Cancelling_closes_only_a_live_offer_and_can_be_repeated()
    {
        Offer accepted = Pending.Accept(Ana, 1, Now, DeliverBy).Offer;
        Offer cancelled = accepted.Cancel().Offer;

        Assert.Equal(OfferStatus.Cancelled, Pending.Cancel().Offer.Status);
        Assert.Equal((OfferStatus.Cancelled, 3), (cancelled.Status, cancelled.Version));
        Assert.Equal(new OfferResult(OfferOutcome.Ok, cancelled, Changed: false), cancelled.Cancel());
        Assert.Equal(OfferOutcome.Conflict, cancelled.Complete(Ana).Outcome);
        Assert.Equal(OfferOutcome.Conflict, Pending.Cancel().Offer.Accept(Ana, 1, Now, DeliverBy).Outcome);
        Assert.Equal(OfferOutcome.Conflict, accepted.Complete(Ana).Offer.Cancel().Outcome);
    }

    /// <summary>Any sequence of requests: the version counts the changes and closed offers stay closed.</summary>
    [Property(MaxTest = 1000)]
    public void Any_sequence_of_requests_respects_the_life_cycle((byte Action, byte Seconds)[] requests)
    {
        Offer offer = Pending;
        foreach ((byte action, byte seconds) in requests)
        {
            DateTimeOffset now = Now.AddSeconds(seconds % 60);
            OfferResult result = (action % 5) switch
            {
                0 => offer.Accept(Ana, offer.Version, now, DeliverBy),
                1 => offer.Decline(Ana, offer.Version, now),
                2 => offer.Expire(now),
                3 => offer.Cancel(),
                _ => offer.Complete(Ana),
            };

            Assert.Equal(offer.Version + (result.Changed ? 1 : 0), result.Offer.Version);
            Assert.Equal(result.Changed, offer.Status != result.Offer.Status);
            if (result.Changed)
            {
                Assert.True(
                    offer.Status == OfferStatus.Pending
                    || (offer.Status, result.Offer.Status) is
                        (OfferStatus.Accepted, OfferStatus.Completed or OfferStatus.Cancelled or OfferStatus.Unconfirmed)
                        or (OfferStatus.Unconfirmed, OfferStatus.Completed));
            }

            offer = result.Offer;
        }
    }
}
