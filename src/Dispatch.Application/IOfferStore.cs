using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>Everything still in progress, used to rebuild the in-memory state after a restart.</summary>
/// <param name="OpenOrders">Orders nobody has accepted yet, in arrival order.</param>
/// <param name="LiveOffers">Offers pending or accepted.</param>
public sealed record ActiveCommitments(IReadOnlyList<Order> OpenOrders, IReadOnlyList<Offer> LiveOffers);

/// <param name="Order">The order as first saved, which may differ from the one just sent.</param>
/// <param name="NeedsCourier">False once someone has accepted it, or once it was cancelled.</param>
/// <param name="Cancelled">Whether it was cancelled. A cancelled order never comes back.</param>
public readonly record struct SavedOrder(Order Order, bool NeedsCourier, bool Cancelled = false);

public enum CancelOutcome
{
    /// <summary>The order is cancelled, now or since an earlier call.</summary>
    Cancelled,

    /// <summary>There is no such order for whoever asked.</summary>
    NotFound,

    /// <summary>The order was delivered, or should have been.</summary>
    TooLate,
}

/// <param name="Outcome">What happened.</param>
/// <param name="Offer">The offer closed along with the order, if there was one.</param>
public readonly record struct CancelResult(CancelOutcome Outcome, Offer? Offer = null);

/// <summary>A courier's live offer and the order it is about.</summary>
public readonly record struct CourierOffer(Offer Offer, Order Order);

/// <summary>
/// Output port: the commitments. It guarantees, even against stale callers, that an order and a
/// courier have at most one live offer, and that each change and its event are saved together.
/// </summary>
public interface IOfferStore
{
    /// <summary>Saves an order. If the id is already known nothing changes, whatever the data sent.</summary>
    ValueTask<SavedOrder> AddOrderAsync(Order order, CancellationToken cancellationToken);

    /// <summary>The offer this courier has to answer or the one they accepted, if any.</summary>
    ValueTask<CourierOffer?> FindByCourierAsync(CourierId courier, CancellationToken cancellationToken);

    ValueTask<ActiveCommitments> LoadActiveAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The same, only about these orders and couriers: which of the orders are still open, and the live
    /// offers that involve any of them.
    /// </summary>
    ValueTask<ActiveCommitments> LookUpAsync(
        IReadOnlyCollection<OrderId> orders, IReadOnlyCollection<CourierId> couriers, CancellationToken cancellationToken);

    /// <summary>
    /// Cancels an order and its live offer together. From then on no offer for it is saved, not even one
    /// decided a moment before.
    /// </summary>
    ValueTask<CancelResult> CancelOrderAsync(
        OrderId id, string owner, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Saves the offers whose order is open and whose courier is free, and skips the others.
    /// Returns the saved ones.
    /// </summary>
    ValueTask<IReadOnlySet<OfferId>> CreateAsync(
        ReadOnlyMemory<Offer> offers, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Applies a state change if the offer is still as it was when read. Otherwise reads it again
    /// and repeats, so <paramref name="change"/> may run more than once and must have no side effects.
    /// </summary>
    ValueTask<OfferResult> ChangeAsync(
        OfferId id, Func<Offer, OfferResult> change, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Closes the live offers past their deadline (see <see cref="Offer.Expire"/>) and returns them.</summary>
    ValueTask<IReadOnlyList<Offer>> ExpireAsync(DateTimeOffset now, CancellationToken cancellationToken);
}
