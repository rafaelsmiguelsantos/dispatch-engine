using Dispatch.Adapters.InMemory;
using Dispatch.Application;
using Dispatch.Domain;
using Dispatch.Tests.Contracts;
using Xunit;

namespace Dispatch.Adapters.Tests;

public sealed class InMemoryOfferStoreTests : OfferStoreContract
{
    private readonly InMemoryOfferStore _store = new(new OfferStoreLimits());

    protected override IOfferStore Store => _store;

    protected override IEventLog Log => _store;

    [Fact]
    public async Task Orders_are_bounded()
    {
        var store = new InMemoryOfferStore(new OfferStoreLimits { MaxOrders = 1 });
        await store.AddOrderAsync(NewOrder(1), Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddOrderAsync(NewOrder(2), Token).AsTask());
        Assert.True((await store.AddOrderAsync(NewOrder(1), Token)).NeedsCourier);
    }

    [Fact]
    public async Task Cancelled_orders_are_forgotten_eventually()
    {
        var store = new InMemoryOfferStore(new OfferStoreLimits { MaxOrders = 4, MaxClosedOffers = 2 });
        for (long id = 1; id <= 50; id++)
        {
            await store.AddOrderAsync(NewOrder(id), Token);
            if (id % 2 == 0) // with and without an offer
            {
                await store.CreateAsync(new[] { NewOffer(id, id) }, Now, Token);
            }

            CancelResult result = await store.CancelOrderAsync(new OrderId(id), "", Now, Token);
            Assert.Equal(CancelOutcome.Cancelled, result.Outcome);
        }

        Assert.Equal(2, store.OfferCount);
    }

    [Fact]
    public async Task Full_outbox_refuses_the_change_instead_of_losing_the_event()
    {
        var store = new InMemoryOfferStore(new OfferStoreLimits { MaxUnpublishedEvents = 1 });
        await store.AddOrderAsync(NewOrder(1), Token);
        Offer offer = NewOffer(1, 1);
        await store.CreateAsync(new[] { offer }, Now, Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => AcceptAsync().AsTask());
        await store.MarkPublishedAsync(await store.ReadUnpublishedAsync(10, Token), Now, Token);
        Assert.True((await AcceptAsync()).Changed);

        ValueTask<OfferResult> AcceptAsync() =>
            store.ChangeAsync(offer.Id, current => current.Accept(offer.Courier, 1, Now, DeliverBy), Now, Token);
    }
}
