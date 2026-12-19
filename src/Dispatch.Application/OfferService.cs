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

        foreach (Offer offer in active.LiveOffers)
        {
            KeepOut(offer);
        }
    }

    /// <summary>What a courier has to do now: answer an offer still in time, or deliver what they accepted.</summary>
    public async ValueTask<CourierOffer?> FindCurrentAsync(CourierId courier, CancellationToken cancellationToken)
    {
        CourierOffer? current = await store.FindByCourierAsync(courier, cancellationToken).ConfigureAwait(false);
        return current?.Offer.ExpiresAt <= clock.GetUtcNow() ? null : current;
    }

    /// <summary>
    /// How an offer ended up. For whoever answered and lost the connection before hearing back.
    /// </summary>
    public ValueTask<OfferResult> FindAsync(OfferId id, CourierId courier, CancellationToken cancellationToken) =>
        store.ChangeAsync(id, offer => offer.ShowTo(courier), clock.GetUtcNow(), cancellationToken);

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
                KeepOut(offer);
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

        if (created.Count < offers.Length)
        {
            await CatchUpAsync([.. offers.Where(offer => !created.Contains(offer.Id))], cancellationToken).ConfigureAwait(false);
        }

        return created.Count;
    }

    public async ValueTask<OfferResult> AcceptAsync(
        OfferId id, CourierId courier, int version, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset deliverBy = (now + options.MaxDelivery).ToWholeMilliseconds();
        OfferResult result = await ChangeAsync(
            id, offer => offer.Accept(courier, version, now, deliverBy), now, cancellationToken).ConfigureAwait(false);

        if (result.Outcome == OfferOutcome.Ok)
        {
            orders.Remove(result.Offer.Order);
            if (result.Changed && result.Offer.IsLive) // a repeated accept may come after the courier moved on
            {
                KeepOut(result.Offer);
            }
        }

        return result;
    }

    /// <summary>The order goes back to the next round, without this courier for a while.</summary>
    public async ValueTask<OfferResult> DeclineAsync(
        OfferId id, CourierId courier, int version, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        OfferResult result = await ChangeAsync(
            id, offer => offer.Decline(courier, version, now), now, cancellationToken).ConfigureAwait(false);

        if (result.Changed)
        {
            BlockAndFree(result.Offer);
        }

        return result;
    }

    /// <summary>The order was delivered: the courier is free for the next round.</summary>
    public async ValueTask<OfferResult> CompleteAsync(OfferId id, CourierId courier, CancellationToken cancellationToken)
    {
        bool reportedLate = false;
        OfferResult result = await ChangeAsync(
            id,
            offer =>
            {
                reportedLate |= offer.Status == OfferStatus.Unconfirmed;
                return offer.Complete(courier);
            },
            clock.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);

        // A late report comes from someone freed long ago, who may already have another offer.
        if (result.Changed && !reportedLate)
        {
            positions.Release(courier);
        }

        return result;
    }

    /// <summary>
    /// Cancels an order at any moment before the delivery. A courier already on it is free for the next
    /// round, and finds out by asking what to do now.
    /// </summary>
    public async ValueTask<CancelOutcome> CancelOrderAsync(OrderId id, string owner, CancellationToken cancellationToken)
    {
        CancelResult result = await store
            .CancelOrderAsync(id, owner, clock.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

        if (result.Outcome == CancelOutcome.Cancelled)
        {
            orders.Remove(id);
            if (result.Offer is { } offer)
            {
                // Also in a repeated call, whose first answer may have been lost. If the courier has moved
                // on since then, the store refuses the next offer and they are kept out again.
                positions.Release(offer.Courier);
            }
        }

        return result.Outcome;
    }

    /// <summary>Takes back the offers nobody answered and gives up on deliveries nobody reported. Returns how many.</summary>
    public async ValueTask<int> ExpireAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Offer> expired = await store.ExpireAsync(clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        foreach (Offer offer in expired)
        {
            if (offer.Status == OfferStatus.Expired)
            {
                BlockAndFree(offer);
            }
            else
            {
                positions.Release(offer.Courier); // the order left when it was accepted
            }
        }

        return expired.Count;
    }

    /// <summary>
    /// The connection can break after the change is saved and before the answer arrives. Asking again is
    /// safe and tells what happened. Only one retry: whoever called can also repeat.
    /// </summary>
    private async ValueTask<OfferResult> ChangeAsync(
        OfferId id, Func<Offer, OfferResult> change, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            return await store.ChangeAsync(id, change, now, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            OfferResult result = await store.ChangeAsync(id, change, now, cancellationToken).ConfigureAwait(false);

            // "Already done" here means done by the attempt that failed, and memory never heard of it.
            return result with { Changed = result.Outcome == OfferOutcome.Ok };
        }
    }

    /// <summary>
    /// The store refused these offers, so memory is behind it. Without catching up, the same refusal
    /// would come back every round, for instance for an order accepted while the connection was down.
    /// </summary>
    private async ValueTask CatchUpAsync(Offer[] refused, CancellationToken cancellationToken)
    {
        ActiveCommitments actual;
        try
        {
            actual = await store.LookUpAsync(
                [.. refused.Select(offer => offer.Order)],
                [.. refused.Select(offer => offer.Courier)],
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            foreach (Offer offer in refused)
            {
                BlockAndFree(offer);
            }

            throw;
        }

        HashSet<OrderId> open = [.. actual.OpenOrders.Select(order => order.Id)];
        foreach (Offer offer in refused)
        {
            Free(offer);
            if (!open.Contains(offer.Order))
            {
                orders.Remove(offer.Order); // an order that closed never opens again
            }
        }

        foreach (Offer live in actual.LiveOffers)
        {
            KeepOut(live);
        }
    }

    private Offer[] CreateOffers(ReadOnlySpan<RoundDecision> decisions, DateTimeOffset now)
    {
        var offers = new Offer[decisions.Length];
        for (int i = 0; i < offers.Length; i++)
        {
            // Version 7 ids start with the time, so new rows go to the end of the primary key index.
            var id = new OfferId(Guid.CreateVersion7(now));
            offers[i] = new Offer(id, decisions[i].Order, decisions[i].Courier, (now + options.Validity).ToWholeMilliseconds());
        }

        return offers;
    }

    /// <summary>Until the offer's deadline plus a margin, so that it ends even if nobody says so.</summary>
    private void KeepOut(Offer offer)
    {
        orders.Hold(offer.Order, offer.ExpiresAt + options.HoldGrace); // ignored once the order was accepted
        positions.Reserve(offer.Courier, offer.ExpiresAt + options.HoldGrace);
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
