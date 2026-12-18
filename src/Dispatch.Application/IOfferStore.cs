using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>Everything still in progress, used to rebuild the in-memory state after a restart.</summary>
/// <param name="OpenOrders">Orders nobody has accepted yet, in arrival order.</param>
/// <param name="LiveOffers">Offers pending or accepted.</param>
public sealed record ActiveCommitments(IReadOnlyList<Order> OpenOrders, IReadOnlyList<Offer> LiveOffers);

/// <param name="Order">The order as first saved, which may differ from the one just sent.</param>
/// <param name="NeedsCourier">False once someone has accepted it.</param>
public readonly record struct SavedOrder(Order Order, bool NeedsCourier);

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
    /// Saves the offers whose order and courier have no live offer, and skips the others.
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

    /// <summary>Expires the pending offers past their deadline and returns them.</summary>
    ValueTask<IReadOnlyList<Offer>> ExpireAsync(DateTimeOffset now, CancellationToken cancellationToken);
}
