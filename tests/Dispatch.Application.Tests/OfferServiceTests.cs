using Dispatch.Domain;
using Xunit;

namespace Dispatch.Application.Tests;

public sealed class OfferServiceTests
{
    private readonly EngineFixture _engine = new(new ConstantTravelTimes(60));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Accepted_order_leaves_and_the_courier_is_busy_until_the_delivery()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        Assert.Equal(OfferOutcome.Ok, (await AcceptAsync(offer)).Outcome);
        Assert.Equal(0, _engine.Pending.Count);

        await _engine.PlaceAsync(11);
        Assert.Empty(await _engine.RoundAsync());

        await _engine.Service.CompleteAsync(offer.Id, offer.Courier, Token);
        Assert.Equal([(11, 1)], await _engine.RoundAsync());
    }

    [Fact]
    public async Task Repeated_accept_after_the_delivery_does_not_reserve_the_courier_again()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        await AcceptAsync(offer);
        await _engine.Service.CompleteAsync(offer.Id, offer.Courier, Token);

        Assert.Equal(OfferOutcome.Ok, (await AcceptAsync(offer)).Outcome);

        await _engine.PlaceAsync(11);
        Assert.Equal([(11, 1)], await _engine.RoundAsync());
    }

    [Fact]
    public async Task Declined_order_goes_to_someone_else_and_the_courier_gets_other_orders()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        await _engine.Service.DeclineAsync(offer.Id, offer.Courier, 1, Token);
        Assert.Empty(await _engine.RoundAsync()); // courier 1 is alone and has just refused it

        _engine.SeeCourier(2);
        await _engine.PlaceAsync(11);
        Assert.Equal([(10, 2), (11, 1)], (await _engine.RoundAsync()).Order());
    }

    [Fact]
    public async Task Order_already_offered_is_not_tried_with_anyone_else_meanwhile()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        _engine.SeeCourier(2);
        await _engine.RoundAsync();
        await _engine.Service.DeclineAsync(offer.Id, offer.Courier, 1, Token);

        // Had the second round tried courier 2, the conflict would have blocked the pair.
        Assert.Equal([(10, 2)], await _engine.RoundAsync());
    }

    [Fact]
    public async Task Refusal_that_arrives_before_the_save_returns_is_not_lost()
    {
        _engine.SeeCourier(1);
        await _engine.PlaceAsync(10);
        _engine.Offers.OnCreated = async () =>
        {
            Offer offer = Assert.Single(await _engine.PendingOffersAsync());
            await _engine.Service.DeclineAsync(offer.Id, offer.Courier, 1, Token);
        };
        await _engine.RoundAsync();
        _engine.Offers.OnCreated = null;

        _engine.SeeCourier(2);
        Assert.Equal([(10, 2)], await _engine.RoundAsync());
    }

    [Fact]
    public async Task Courier_is_asked_again_after_the_cooldown()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        await _engine.Service.DeclineAsync(offer.Id, offer.Courier, 1, Token);

        _engine.Clock.Advance(_engine.Options.RefusalCooldown);
        _engine.SeeCourier(1);
        Assert.Equal([(10, 1)], await _engine.RoundAsync());
    }

    [Fact]
    public async Task Unanswered_offer_expires_and_the_order_goes_to_someone_else()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        _engine.Clock.Advance(_engine.Options.Validity);
        _engine.SeeCourier(1);
        _engine.SeeCourier(2);

        Assert.Equal(1, await _engine.Service.ExpireAsync(Token));
        Assert.Equal([(10, 2)], await _engine.RoundAsync());
        Assert.Equal(OfferOutcome.Expired, (await AcceptAsync(offer)).Outcome);
    }

    [Fact]
    public async Task Returned_order_keeps_its_place_in_the_queue()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        await _engine.PlaceAsync(11);
        await _engine.Service.DeclineAsync(offer.Id, offer.Courier, 1, Token);

        var ids = new OrderId[3];
        DateTimeOffset now = _engine.Clock.GetUtcNow();
        Assert.Equal(2, _engine.Pending.CopyDue(now, now, ids, new GeoPoint[3], new DateTimeOffset[3]));
        Assert.Equal([10, 11], ids[..2].Select(id => id.Value));
    }

    [Fact]
    public async Task Offer_saved_whose_answer_was_lost_can_still_be_accepted()
    {
        _engine.SeeCourier(1);
        await _engine.PlaceAsync(10);
        _engine.Offers.FailAfter = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.Scheduler.RunRoundAsync(Token).AsTask());

        // Memory believes nothing happened. The store does not let the order be offered twice.
        Offer saved = Assert.Single(await _engine.PendingOffersAsync());
        _engine.SeeCourier(2);
        Assert.Equal([(10, 1)], await _engine.RoundAsync());

        Assert.Equal(OfferOutcome.Ok, (await AcceptAsync(saved)).Outcome);
        Assert.Equal(0, _engine.Pending.Count);
    }

    [Fact]
    public async Task Expiry_saved_whose_answer_was_lost_does_not_trap_the_order()
    {
        await _engine.OfferAsync(10, courier: 1);
        _engine.Clock.Advance(_engine.Options.Validity);
        _engine.Offers.FailAfter = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.Service.ExpireAsync(Token).AsTask());
        _engine.SeeCourier(1);
        Assert.Empty(await _engine.RoundAsync());

        _engine.Clock.Advance(_engine.Options.HoldGrace);
        Assert.Equal([(10, 1)], await _engine.RoundAsync());
    }

    [Fact]
    public async Task Accept_saved_whose_answer_was_lost_is_confirmed_on_the_spot()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        _engine.Offers.FailAfter = true;

        OfferResult result = await AcceptAsync(offer);
        Assert.Equal((OfferOutcome.Ok, OfferStatus.Accepted), (result.Outcome, result.Offer.Status));
        Assert.Equal(0, _engine.Pending.Count);

        // Well past the hold of the offer itself: the courier is busy because of the delivery.
        _engine.Clock.Advance(TimeSpan.FromMinutes(5));
        _engine.SeeCourier(1);
        await _engine.PlaceAsync(11);
        Assert.Empty(await _engine.RoundAsync());
        Assert.Equal(OfferStatus.Accepted, (await _engine.Service.FindAsync(offer.Id, offer.Courier, Token)).Offer.Status);
        Assert.Equal(OfferResult.NotFound, await _engine.Service.FindAsync(offer.Id, new CourierId(2), Token));
    }

    [Fact]
    public async Task Memory_catches_up_with_an_accept_it_never_heard_of()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        DateTimeOffset now = _engine.Clock.GetUtcNow();
        await _engine.Memory.ChangeAsync(
            offer.Id, current => current.Accept(offer.Courier, 1, now, now.AddHours(1)), now, Token); // behind its back

        _engine.Clock.Advance(_engine.Options.Validity + _engine.Options.HoldGrace);
        _engine.SeeCourier(1);
        _engine.SeeCourier(2);
        Assert.Equal(1, _engine.Pending.Count);

        await _engine.RoundAsync(); // the store refuses, and that is how memory finds out
        Assert.Equal(0, _engine.Pending.Count);
        await _engine.PlaceAsync(11);
        await _engine.PlaceAsync(12);
        Assert.Equal([2], (await _engine.RoundAsync()).Select(pair => pair.Courier)); // courier 1 is delivering
    }

    [Fact]
    public async Task Cancelled_order_leaves_and_the_courier_gets_another()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        await AcceptAsync(offer);
        await _engine.PlaceAsync(11);
        Assert.Equal(CancelOutcome.NotFound, await CancelAsync(10, "someone else"));
        Assert.Equal(CancelOutcome.Cancelled, await CancelAsync(10));
        Assert.Equal(CancelOutcome.Cancelled, await CancelAsync(10));

        Assert.Equal([(11, 1)], await _engine.RoundAsync());
        Assert.Equal(AddOrderResult.Cancelled, await _engine.PlaceAsync(10));

        Assert.Equal(CancelOutcome.Cancelled, await CancelAsync(11));
        Assert.Equal(0, _engine.Pending.Count);
        Assert.Empty(await _engine.RoundAsync());

        Task<CancelOutcome> CancelAsync(long id, string owner = "") =>
            _engine.Service.CancelOrderAsync(new OrderId(id), owner, Token).AsTask();
    }

    [Fact]
    public async Task Delivery_never_reported_gives_the_courier_back_at_the_deadline()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        await AcceptAsync(offer);
        _engine.Clock.Advance(_engine.Options.MaxDelivery);
        _engine.SeeCourier(1);
        await _engine.PlaceAsync(11);
        Assert.Empty(await _engine.RoundAsync());

        Assert.Equal(1, await _engine.Service.ExpireAsync(Token));
        Assert.Equal([(11, 1)], await _engine.RoundAsync());

        // The late report must not free someone who already has another offer.
        Assert.Equal(OfferOutcome.Ok, (await _engine.Service.CompleteAsync(offer.Id, offer.Courier, Token)).Outcome);
        await _engine.PlaceAsync(12);
        _engine.Offers.OnCreated = () => throw new InvalidOperationException("The courier went back to the rounds.");
        Assert.Equal([(11, 1)], await _engine.RoundAsync());
    }

    [Fact]
    public async Task Restart_continues_where_it_stopped()
    {
        Offer accepted = await _engine.OfferAsync(10, courier: 1);
        await AcceptAsync(accepted);
        Offer pending = await _engine.OfferAsync(11, courier: 2);
        await _engine.PlaceAsync(12);

        var restarted = new EngineFixture(new ConstantTravelTimes(60), restartedFrom: _engine);
        await restarted.Service.RecoverAsync(Token);
        restarted.SeeCourier(1);
        restarted.SeeCourier(2);
        Assert.Equal(2, restarted.Pending.Count);
        Assert.Equal([(11, 2)], await restarted.RoundAsync()); // both couriers are still busy

        await restarted.Service.DeclineAsync(pending.Id, pending.Courier, 1, Token);
        Assert.Equal([(12, 2)], await restarted.RoundAsync());
    }

    [Fact]
    public async Task Order_joins_the_rounds_only_after_it_is_saved()
    {
        _engine.SeeCourier(1);
        _engine.Offers.FailBefore = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.PlaceAsync(10));
        Assert.Equal(0, _engine.Pending.Count);

        // Saved, but the answer was lost: whoever sent it tries again and it joins once.
        _engine.Offers.FailAfter = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.PlaceAsync(10));
        Assert.Equal(AddOrderResult.Added, await _engine.PlaceAsync(10));
        Assert.Equal(AddOrderResult.Duplicate, await _engine.PlaceAsync(10));
        Assert.Equal([(10, 1)], await _engine.RoundAsync());
    }

    [Fact]
    public async Task Delivered_order_is_not_accepted_again_by_the_intake()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        await AcceptAsync(offer);

        Assert.Equal(AddOrderResult.Duplicate, await _engine.PlaceAsync(10));
        Assert.Equal(0, _engine.Pending.Count);
    }

    [Fact]
    public async Task Order_id_reused_with_other_data_is_refused_before_and_after_the_accept()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        Assert.Equal(AddOrderResult.Duplicate, await _engine.PlaceAsync(10));
        Assert.Equal(AddOrderResult.Conflict, await _engine.PlaceAsync(10, readyInMinutes: 5));

        await AcceptAsync(offer);
        Assert.Equal(AddOrderResult.Conflict, await _engine.PlaceAsync(10, readyInMinutes: 5));
        Assert.Equal(0, _engine.Pending.Count);
    }

    [Fact]
    public async Task Repeated_order_hears_nothing_definitive_while_the_first_is_being_saved()
    {
        var saving = new TaskCompletionSource();
        _engine.Offers.BeforeSavingOrder = () => saving.Task;
        Task<AddOrderResult> first = _engine.PlaceAsync(10);

        Assert.Equal(AddOrderResult.InProgress, await _engine.PlaceAsync(10));

        saving.SetResult();
        Assert.Equal(AddOrderResult.Added, await first);
        Assert.Equal(AddOrderResult.Duplicate, await _engine.PlaceAsync(10));
    }

    [Fact]
    public async Task Courier_sees_the_offer_until_its_deadline_and_the_delivery_until_its_end()
    {
        Offer offer = await _engine.OfferAsync(10, courier: 1);
        Assert.Equal(offer, (await FindAsync())!.Value.Offer);
        _engine.Clock.Advance(_engine.Options.Validity);
        Assert.Null(await FindAsync()); // late, even before the sweep

        await _engine.Service.ExpireAsync(Token);
        Offer second = await _engine.OfferAsync(11, courier: 1);
        await AcceptAsync(second);
        _engine.Clock.Advance(_engine.Options.Validity);
        Assert.Equal(OfferStatus.Accepted, (await FindAsync())!.Value.Offer.Status);

        Task<CourierOffer?> FindAsync() => _engine.Service.FindCurrentAsync(new CourierId(1), Token).AsTask();
    }

    [Fact]
    public void Blocked_pairs_are_bounded_and_the_oldest_gives_way()
    {
        var blocked = new BlockedPairs(_engine.Clock, TimeSpan.FromMinutes(1), capacity: 2);
        OrderId[] orders = [new(1), new(2), new(3)];
        CourierId[] couriers = [new(7), new(8)];
        blocked.Add(new OrderId(1), new CourierId(7));
        blocked.Add(new OrderId(2), new CourierId(8));
        blocked.Add(new OrderId(3), new CourierId(7));

        var cells = new int[6];
        Assert.Equal(2, blocked.CopyCells(orders, couriers, cells));
        Assert.Equal([3, 4], cells[..2]);
        Assert.Equal(0, blocked.CopyCells(orders.AsSpan(0, 1), couriers, cells));

        _engine.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, blocked.CopyCells(orders, couriers, cells));
    }

    private Task<OfferResult> AcceptAsync(Offer offer) =>
        _engine.Service.AcceptAsync(offer.Id, offer.Courier, offer.Version, Token).AsTask();
}
