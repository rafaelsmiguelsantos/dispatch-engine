using FsCheck.Xunit;
using Xunit;

namespace Dispatch.Domain.Tests;

public sealed class OfferTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
    private static readonly CourierId Ana = new(1);
    private static readonly CourierId Bruno = new(2);
    private static readonly Offer Pending = new(new OfferId(Guid.NewGuid()), new OrderId(10), Ana, Now.AddSeconds(30));

    [Fact]
    public void Accept_within_the_deadline_creates_the_assignment()
    {
        OfferResult result = Pending.Accept(Ana, version: 1, Now.AddSeconds(29));

        Assert.Equal((OfferOutcome.Ok, true), (result.Outcome, result.Changed));
        Assert.Equal(Pending with { Status = OfferStatus.Accepted, Version = 2 }, result.Offer);
    }

    [Fact]
    public void Repeated_accept_returns_the_same_result_even_after_the_deadline()
    {
        OfferResult first = Pending.Accept(Ana, 1, Now);
        OfferResult repeated = first.Offer.Accept(Ana, 1, Now.AddHours(1));

        Assert.Equal(first with { Changed = false }, repeated);
        Assert.Equal(OfferOutcome.Ok, first.Offer.Complete(Ana).Offer.Accept(Ana, 1, Now).Outcome);
    }

    [Fact]
    public void Deadline_itself_is_already_too_late_even_before_anyone_marks_it()
    {
        Assert.Equal(OfferOutcome.Expired, Pending.Accept(Ana, 1, Pending.ExpiresAt).Outcome);
        Assert.Equal(OfferOutcome.Expired, Pending.Expire(Pending.ExpiresAt).Offer.Accept(Ana, 1, Now).Outcome);
        Assert.False(Pending.Expire(Pending.ExpiresAt.AddTicks(-1)).Changed);
    }

    [Fact]
    public void Old_version_conflicts()
    {
        Offer reissued = Pending with { Version = 2 };

        Assert.Equal(OfferOutcome.Conflict, reissued.Accept(Ana, 1, Now).Outcome);
        Assert.Equal(OfferOutcome.Ok, reissued.Accept(Ana, 2, Now).Outcome);
    }

    [Fact]
    public void Another_courier_finds_nothing()
    {
        Assert.Equal(OfferResult.NotFound, Pending.Accept(Bruno, 1, Now));
        Assert.Equal(OfferResult.NotFound, Pending.Decline(Bruno, 1, Now));
        Assert.Equal(OfferResult.NotFound, Pending.Accept(Ana, 1, Now).Offer.Complete(Bruno));
    }

    [Fact]
    public void Only_an_accepted_offer_can_be_completed()
    {
        Assert.Equal(OfferOutcome.Conflict, Pending.Complete(Ana).Outcome);
        Assert.Equal(OfferOutcome.Conflict, Pending.Decline(Ana, 1, Now).Offer.Complete(Ana).Outcome);
        Assert.Equal(OfferStatus.Completed, Pending.Accept(Ana, 1, Now).Offer.Complete(Ana).Offer.Status);
    }

    /// <summary>Any sequence of requests: the version counts the changes and closed offers stay closed.</summary>
    [Property(MaxTest = 1000)]
    public void Any_sequence_of_requests_respects_the_life_cycle((byte Action, byte Seconds)[] requests)
    {
        Offer offer = Pending;
        foreach ((byte action, byte seconds) in requests)
        {
            DateTimeOffset now = Now.AddSeconds(seconds % 60);
            OfferResult result = (action % 4) switch
            {
                0 => offer.Accept(Ana, offer.Version, now),
                1 => offer.Decline(Ana, offer.Version, now),
                2 => offer.Expire(now),
                _ => offer.Complete(Ana),
            };

            Assert.Equal(offer.Version + (result.Changed ? 1 : 0), result.Offer.Version);
            Assert.Equal(result.Changed, offer.Status != result.Offer.Status);
            if (result.Changed)
            {
                Assert.True(
                    offer.Status == OfferStatus.Pending
                    || (offer.Status, result.Offer.Status) == (OfferStatus.Accepted, OfferStatus.Completed));
            }

            offer = result.Offer;
        }
    }
}
