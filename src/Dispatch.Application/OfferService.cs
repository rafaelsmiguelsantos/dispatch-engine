using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>
/// Use cases of the offer life cycle. The store holds the truth. Memory only keeps orders and
/// couriers out of the rounds, always with a deadline: if a change is saved but its answer is lost,
/// they come back on their own and the store rejects whatever no longer applies.
/// </summary>
public sealed class OfferService(
    IOfferStore store,
    PendingOrders orders,
    IPositionStore positions,
    BlockedPairs blocked,
    TimeProvider clock,
    OfferOptions options)
{
    /// <summary>Rebuilds the in-memory state. Call it once, before the rounds start.</summary>
    public async ValueTask RecoverAsync(CancellationToken cancellationToken)
    {
        ActiveCommitments active = await store.LoadActiveAsync(cancellationToken).ConfigureAwait(false);
        foreach (Order order in active.OpenOrders)
        {
            if (orders.TryAdd(order) == AddOrderResult.Full)
            {
                throw new InvalidOperationException("There are more open orders than the engine can hold.");
            }
        }

        DateTimeOffset deliveryEnd = clock.GetUtcNow() + options.MaxDelivery;
        foreach (Offer offer in active.LiveOffers)
        {
            if (offer.Status == OfferStatus.Pending)
            {
                orders.Hold(offer.Order, offer.ExpiresAt + options.HoldGrace);
                positions.Reserve(offer.Courier, offer.ExpiresAt + options.HoldGrace);
            }
            else
            {
                positions.Reserve(offer.Courier, deliveryEnd);
            }
        }
    }

    /// <summary>What a courier has to do now: answer an offer still in time, or deliver what they accepted.</summary>
    public async ValueTask<CourierOffer?> FindCurrentAsync(CourierId courier, CancellationToken cancellationToken)
    {
        CourierOffer? current = await store.FindByCourierAsync(courier, cancellationToken).ConfigureAwait(false);
        return current is { Offer: { Status: OfferStatus.Pending } offer } && offer.ExpiresAt <= clock.GetUtcNow()
            ? null
            : current;
    }

    /// <summary>Offers each pair of a round. Returns how many offers were created.</summary>
    public async ValueTask<int> OfferAsync(ReadOnlyMemory<RoundDecision> decisions, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        Offer[] offers = CreateOffers(decisions.Span, now);
        IReadOnlySet<OfferId> created;
        try
        {
            // Before saving: the answer to an offer can arrive before CreateAsync returns.
            foreach (Offer offer in offers)
            {
                orders.Hold(offer.Order, offer.ExpiresAt + options.HoldGrace);
                positions.Reserve(offer.Courier, offer.ExpiresAt + options.HoldGrace);
            }

            created = await store.CreateAsync(offers, now, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            foreach (Offer offer in offers)
            {
                Free(offer);
            }

            throw;
        }

        foreach (Offer offer in offers)
        {
            if (!created.Contains(offer.Id))
            {
                // Memory was behind the store. Blocking the pair avoids the same conflict next round.
                BlockAndFree(offer);
            }
        }

        return created.Count;
    }

    public async ValueTask<OfferResult> AcceptAsync(
        OfferId id, CourierId courier, int version, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        OfferResult result = await store
            .ChangeAsync(id, offer => offer.Accept(courier, version, now), now, cancellationToken)
            .ConfigureAwait(false);

        if (result.Outcome == OfferOutcome.Ok)
        {
            orders.Remove(result.Offer.Order);
            if (result.Changed) // a repeated accept may come after the courier moved on
            {
                positions.Reserve(courier, now + options.MaxDelivery);
            }
        }

        return result;
    }

    /// <summary>The order goes back to the next round, without this courier for a while.</summary>
    public async ValueTask<OfferResult> DeclineAsync(
        OfferId id, CourierId courier, int version, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        OfferResult result = await store
            .ChangeAsync(id, offer => offer.Decline(courier, version, now), now, cancellationToken)
            .ConfigureAwait(false);

        if (result.Changed)
        {
            BlockAndFree(result.Offer);
        }

        return result;
    }

    /// <summary>The order was delivered: the courier is free for the next round.</summary>
    public async ValueTask<OfferResult> CompleteAsync(OfferId id, CourierId courier, CancellationToken cancellationToken)
    {
        OfferResult result = await store
            .ChangeAsync(id, offer => offer.Complete(courier), clock.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

        if (result.Changed)
        {
            positions.Release(courier);
        }

        return result;
    }

    /// <summary>Takes back the offers nobody answered in time. Returns how many.</summary>
    public async ValueTask<int> ExpireAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Offer> expired = await store.ExpireAsync(clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        foreach (Offer offer in expired)
        {
            BlockAndFree(offer);
        }

        return expired.Count;
    }

    private Offer[] CreateOffers(ReadOnlySpan<RoundDecision> decisions, DateTimeOffset now)
    {
        var offers = new Offer[decisions.Length];
        for (int i = 0; i < offers.Length; i++)
        {
            // Version 7 ids start with the time, so new rows go to the end of the primary key index.
            var id = new OfferId(Guid.CreateVersion7(now));
            offers[i] = new Offer(id, decisions[i].Order, decisions[i].Courier, now + options.Validity);
        }

        return offers;
    }

    private void BlockAndFree(Offer offer)
    {
        blocked.Add(offer.Order, offer.Courier); // first, or a round in between could repeat the pair
        Free(offer);
    }

    private void Free(Offer offer)
    {
        orders.Release(offer.Order);
        positions.Release(offer.Courier);
    }
}
