using Dispatch.Application;
using Dispatch.Domain;
using Xunit;

namespace Dispatch.Tests.Contracts;

/// <summary>What every offer store must do. The same tests run against memory and PostgreSQL.</summary>
public abstract class OfferStoreContract
{
    protected static readonly DateTimeOffset Now = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
    protected static readonly DateTimeOffset DeliverBy = Now.AddHours(1);

    protected abstract IOfferStore Store { get; }

    protected abstract IEventLog Log { get; }

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Saving_an_order_again_returns_the_first_one_and_whether_it_needs_a_courier()
    {
        var open = new SavedOrder(NewOrder(1), NeedsCourier: true);
        Assert.Equal(open, await Store.AddOrderAsync(NewOrder(1), Token));
        Assert.Equal(open, await Store.AddOrderAsync(NewOrder(1) with { FoodReadyAt = Now }, Token));

        Offer offer = await CreateAsync(1, courier: 1);
        Assert.Equal(open, await Store.AddOrderAsync(NewOrder(1), Token));

        await AcceptAsync(offer);
        Assert.False((await Store.AddOrderAsync(NewOrder(1), Token)).NeedsCourier);
        await CompleteAsync(offer);
        Assert.False((await Store.AddOrderAsync(NewOrder(1), Token)).NeedsCourier);
    }

    [Fact]
    public async Task Simultaneous_saves_of_one_id_all_see_the_same_order()
    {
        for (long id = 1; id <= 20; id++)
        {
            SavedOrder[] saved = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(
                () => Store.AddOrderAsync(NewOrder(id) with { FoodReadyAt = Now.AddMinutes(n) }, Token).AsTask(), Token)));

            Assert.Single(saved.Distinct());
        }
    }

    [Fact]
    public async Task Courier_finds_only_their_live_offer()
    {
        await AddOrdersAsync(1);
        Assert.Null(await Store.FindByCourierAsync(new CourierId(1), Token));

        Offer offer = await CreateAsync(1, courier: 1);
        Assert.Equal(new CourierOffer(offer, NewOrder(1)), await Store.FindByCourierAsync(new CourierId(1), Token));
        Assert.Null(await Store.FindByCourierAsync(new CourierId(2), Token));

        OfferResult accepted = await AcceptAsync(offer);
        Assert.Equal(accepted.Offer, (await Store.FindByCourierAsync(new CourierId(1), Token))!.Value.Offer);

        await CompleteAsync(offer);
        Assert.Null(await Store.FindByCourierAsync(new CourierId(1), Token));
    }

    [Fact]
    public async Task Order_and_courier_have_one_live_offer_each()
    {
        await AddOrdersAsync(1, 2, 3);
        Offer live = await CreateAsync(1, courier: 1);

        Offer sameOrder = NewOffer(1, 2);
        Offer sameCourier = NewOffer(2, 1);
        Offer free = NewOffer(3, 3);
        IReadOnlySet<OfferId> created = await Store.CreateAsync(new[] { sameOrder, sameCourier, free }, Now, Token);
        Assert.Equal([free.Id], created);

        // Accepting does not open the way either: an accepted offer is the assignment.
        await AcceptAsync(live);
        Assert.Empty(await Store.CreateAsync(new[] { NewOffer(1, 2), NewOffer(2, 1) }, Now, Token));
    }

    [Fact]
    public async Task Delivery_frees_the_courier_but_not_the_order()
    {
        await AddOrdersAsync(1, 2);
        Offer offer = await CreateAsync(1, courier: 1);
        await AcceptAsync(offer);
        await CompleteAsync(offer);

        Assert.Empty(await Store.CreateAsync(new[] { NewOffer(1, 2) }, Now, Token));
        Assert.Single(await Store.CreateAsync(new[] { NewOffer(2, 1) }, Now, Token));
    }

    [Fact]
    public async Task Declined_order_can_be_offered_again()
    {
        await AddOrdersAsync(1);
        Offer offer = await CreateAsync(1, courier: 1);
        await Store.ChangeAsync(offer.Id, current => current.Decline(offer.Courier, 1, Now), Now, Token);

        Assert.Single(await Store.CreateAsync(new[] { NewOffer(1, 2) }, Now, Token));
    }

    [Fact]
    public async Task Repeated_accept_returns_the_same_result_and_records_one_event()
    {
        await AddOrdersAsync(1);
        Offer offer = await CreateAsync(1, courier: 1);

        OfferResult first = await AcceptAsync(offer);
        OfferResult second = await AcceptAsync(offer);

        Assert.Equal((OfferOutcome.Ok, true), (first.Outcome, first.Changed));
        Assert.Equal(first with { Changed = false }, second);
        Assert.Equal([OfferStatus.Pending, OfferStatus.Accepted], (await EventsAsync()).Select(item => item.Offer.Status));
    }

    [Fact]
    public async Task Simultaneous_accept_and_decline_have_a_single_winner()
    {
        const int Offers = 20;
        await AddOrdersAsync([.. Enumerable.Range(1, Offers).Select(id => (long)id)]);
        for (long id = 1; id <= Offers; id++)
        {
            Offer offer = await CreateAsync(id, courier: id);
            OfferResult[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(
                () => Store.ChangeAsync(
                    offer.Id,
                    current => n % 2 == 0 ? current.Accept(offer.Courier, 1, Now, DeliverBy) : current.Decline(offer.Courier, 1, Now),
                    Now,
                    Token).AsTask(),
                Token)));

            Assert.Single(results, result => result.Changed);
            Assert.Equal(4, results.Count(result => result.Outcome == OfferOutcome.Ok));
            Assert.Single(results.Select(result => result.Offer).Distinct());
        }

        Assert.Equal(2 * Offers, (await EventsAsync()).Count);
    }

    [Fact]
    public async Task Only_late_unanswered_offers_expire()
    {
        await AddOrdersAsync(1, 2, 3);
        Offer late = await CreateAsync(1, courier: 1);
        Offer accepted = await CreateAsync(2, courier: 2);
        await AcceptAsync(accepted);
        await Store.CreateAsync(new[] { NewOffer(3, 3) with { ExpiresAt = late.ExpiresAt.AddSeconds(1) } }, Now, Token);

        Assert.Empty(await Store.ExpireAsync(late.ExpiresAt.AddSeconds(-1), Token));
        Offer expired = Assert.Single(await Store.ExpireAsync(late.ExpiresAt, Token));

        Assert.Equal(late with { Status = OfferStatus.Expired, Version = 2 }, expired);
        Assert.Empty(await Store.ExpireAsync(late.ExpiresAt, Token));
        Assert.Equal(expired, (await EventsAsync())[^1].Offer);
    }

    [Fact]
    public async Task Delivery_never_reported_frees_the_courier_but_not_the_order()
    {
        await AddOrdersAsync(1, 2);
        Offer offer = await CreateAsync(1, courier: 1);
        await AcceptAsync(offer);

        Offer unconfirmed = Assert.Single(await Store.ExpireAsync(DeliverBy, Token));
        Assert.Equal((offer.Id, OfferStatus.Unconfirmed, 3), (unconfirmed.Id, unconfirmed.Status, unconfirmed.Version));
        Assert.Empty(await Store.CreateAsync(new[] { NewOffer(1, 2) }, Now, Token));
        Assert.False((await Store.AddOrderAsync(NewOrder(1), Token)).NeedsCourier);

        // The late report closes the old delivery and does not touch what the courier is doing now.
        Offer current = await CreateAsync(2, courier: 1);
        await CompleteAsync(offer);
        Assert.Equal(current, (await Store.FindByCourierAsync(new CourierId(1), Token))!.Value.Offer);
        Assert.Equal(OfferStatus.Completed, (await EventsAsync())[^1].Offer.Status);
    }

    [Theory]
    [InlineData(OfferStatus.Pending)]
    [InlineData(OfferStatus.Accepted)]
    public async Task Cancelling_an_order_closes_its_offer_and_frees_the_courier(OfferStatus status)
    {
        await AddOrdersAsync(1, 2);
        Offer offer = await CreateAsync(1, courier: 1);
        if (status == OfferStatus.Accepted)
        {
            await AcceptAsync(offer);
        }

        CancelResult first = await CancelAsync(1);
        Assert.Equal((CancelOutcome.Cancelled, offer.Id, OfferStatus.Cancelled), (first.Outcome, first.Offer!.Value.Id, first.Offer.Value.Status));
        Assert.Equal(first, await CancelAsync(1));
        Assert.Equal(first.Offer, (await EventsAsync())[^1].Offer);
        Assert.Single(await EventsAsync(), item => item.Offer.Status == OfferStatus.Cancelled);

        Assert.Equal(new SavedOrder(NewOrder(1), NeedsCourier: false, Cancelled: true), await Store.AddOrderAsync(NewOrder(1), Token));
        Assert.Null(await Store.FindByCourierAsync(new CourierId(1), Token));
        Offer[] next = [NewOffer(1, 2), NewOffer(2, 1)];
        Assert.Equal([next[1].Id], await Store.CreateAsync(next, Now, Token));
    }

    [Fact]
    public async Task Only_the_owner_cancels_and_only_before_the_delivery()
    {
        await Store.AddOrderAsync(NewOrder(1) with { Owner = "pizzeria" }, Token);
        Assert.Equal(CancelOutcome.NotFound, (await CancelAsync(1)).Outcome);
        Assert.Equal(CancelOutcome.NotFound, (await CancelAsync(9)).Outcome);

        Offer offer = await CreateAsync(1, courier: 1);
        await AcceptAsync(offer);
        await CompleteAsync(offer);
        Assert.Equal(CancelOutcome.TooLate, (await CancelAsync(1, "pizzeria")).Outcome);

        await AddOrdersAsync(2);
        Assert.Equal(new CancelResult(CancelOutcome.Cancelled), await CancelAsync(2));
        Assert.Empty((await Store.LoadActiveAsync(Token)).OpenOrders);
    }

    /// <summary>Whoever comes first, a cancelled order must never be left with a live offer.</summary>
    [Fact]
    public async Task Simultaneous_offer_and_cancellation_leave_nothing_behind()
    {
        for (long id = 1; id <= 40; id++)
        {
            await AddOrdersAsync(id);
            Offer offer = NewOffer(id, courier: id);
            await Task.WhenAll(
                Task.Run(() => Store.CreateAsync(new[] { offer }, Now, Token).AsTask(), Token),
                Task.Run(() => CancelAsync(id), Token));

            Assert.Null(await Store.FindByCourierAsync(new CourierId(id), Token));
        }
    }

    [Fact]
    public async Task Simultaneous_delivery_and_cancellation_have_a_single_winner()
    {
        for (long id = 1; id <= 20; id++)
        {
            await AddOrdersAsync(id);
            Offer offer = await CreateAsync(id, courier: id);
            await AcceptAsync(offer);

            Task<OfferResult> delivery = Task.Run(
                () => Store.ChangeAsync(offer.Id, current => current.Complete(offer.Courier), Now, Token).AsTask(), Token);
            CancelResult cancelled = await Task.Run(() => CancelAsync(id), Token);

            Assert.NotEqual((await delivery).Changed, cancelled.Outcome == CancelOutcome.Cancelled);
        }
    }

    [Fact]
    public async Task Look_up_tells_what_is_open_and_who_is_busy()
    {
        await AddOrdersAsync(1, 2, 3, 4);
        Offer pending = await CreateAsync(1, courier: 1);
        Offer accepted = await CreateAsync(2, courier: 2);
        OfferResult after = await AcceptAsync(accepted);
        await CancelAsync(3);

        ActiveCommitments found = await Store.LookUpAsync(
            [new OrderId(1), new OrderId(2), new OrderId(3), new OrderId(9)], [new CourierId(2), new CourierId(7)], Token);

        Assert.Equal([NewOrder(1)], found.OpenOrders);
        Assert.Equal([pending, after.Offer], found.LiveOffers.OrderBy(offer => offer.Courier.Value));
    }

    [Fact]
    public async Task Active_commitments_are_enough_to_rebuild_the_memory()
    {
        await AddOrdersAsync(5, 4, 3, 2, 1);
        Offer pending = await CreateAsync(5, courier: 1);
        Offer accepted = await CreateAsync(4, courier: 2);
        Offer completed = await CreateAsync(3, courier: 3);
        Offer declined = await CreateAsync(2, courier: 4);
        await AcceptAsync(accepted);
        await AcceptAsync(completed);
        await CompleteAsync(completed);
        await Store.ChangeAsync(declined.Id, current => current.Decline(declined.Courier, 1, Now), Now, Token);

        ActiveCommitments active = await Store.LoadActiveAsync(Token);

        Assert.Equal([NewOrder(5), NewOrder(2), NewOrder(1)], active.OpenOrders);
        Assert.Equal(
            [pending, accepted with { Status = OfferStatus.Accepted, Version = 2, ExpiresAt = DeliverBy }],
            active.LiveOffers.OrderBy(offer => offer.Courier.Value));
    }

    [Fact]
    public async Task Unknown_offer_is_not_found() => Assert.Equal(
        OfferResult.NotFound,
        await Store.ChangeAsync(new OfferId(Guid.NewGuid()), offer => offer.Complete(offer.Courier), Now, Token));

    [Fact]
    public async Task Offer_for_an_order_never_saved_fails_as_a_whole()
    {
        await AddOrdersAsync(1);

        await Assert.ThrowsAnyAsync<Exception>(
            () => Store.CreateAsync(new[] { NewOffer(1, 1), NewOffer(99, 2) }, Now, Token).AsTask());

        Assert.Empty(await EventsAsync());
        Assert.Single(await Store.CreateAsync(new[] { NewOffer(1, 1) }, Now, Token));
    }

    [Fact]
    public async Task Published_events_leave_the_outbox_and_the_others_stay()
    {
        await AddOrdersAsync(1, 2, 3);
        await CreateAsync(1, courier: 1);
        await CreateAsync(2, courier: 2);
        await CreateAsync(3, courier: 3);

        IReadOnlyList<DispatchEvent> batch = await Log.ReadUnpublishedAsync(2, Token);
        Assert.Equal([1, 2], batch.Select(item => item.Offer.Order.Value));
        Assert.All(batch, item => Assert.Equal(Now, item.OccurredAt));
        await Log.MarkPublishedAsync(batch, Now, Token);

        Assert.Equal(3, Assert.Single(await EventsAsync()).Offer.Order.Value);
    }

    protected static Order NewOrder(long id) => new(new OrderId(id), new GeoPoint(-23.5503, -46.6339), Now.AddMinutes(id));

    protected static Offer NewOffer(long order, long courier) =>
        new(new OfferId(Guid.NewGuid()), new OrderId(order), new CourierId(courier), Now.AddSeconds(30));

    protected async Task AddOrdersAsync(params long[] ids)
    {
        foreach (long id in ids)
        {
            await Store.AddOrderAsync(NewOrder(id), Token);
        }
    }

    protected async Task<Offer> CreateAsync(long order, long courier)
    {
        Offer offer = NewOffer(order, courier);
        Assert.Single(await Store.CreateAsync(new[] { offer }, Now, Token));
        return offer;
    }

    protected ValueTask<OfferResult> AcceptAsync(Offer offer) =>
        Store.ChangeAsync(offer.Id, current => current.Accept(offer.Courier, 1, Now, DeliverBy), Now, Token);

    private Task<CancelResult> CancelAsync(long order, string owner = "") =>
        Store.CancelOrderAsync(new OrderId(order), owner, Now, Token).AsTask();

    private async Task CompleteAsync(Offer offer) =>
        Assert.True((await Store.ChangeAsync(offer.Id, current => current.Complete(offer.Courier), Now, Token)).Changed);

    private async Task<IReadOnlyList<DispatchEvent>> EventsAsync() => await Log.ReadUnpublishedAsync(1000, Token);
}
