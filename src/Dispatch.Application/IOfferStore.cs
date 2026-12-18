using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>Everything still in progress, used to rebuild the in-memory state after a restart.</summary>
/// <param name="OpenOrders">Orders nobody has accepted yet, in arrival order.</param>
/// <param name="LiveOffers">Offers pending or accepted.</param>
public sealed record ActiveCommitments(IReadOnlyList<Order> OpenOrders, IReadOnlyList<Offer> LiveOffers);

/// <summary>
/// Output port: the commitments. It guarantees, even against stale callers, that an order and a
/// courier have at most one live offer, and that each change and its event are saved together.
/// </summary>
public interface IOfferStore
{
    /// <summary>Saves an order. Saving it again changes nothing. Returns false if it already has a courier.</summary>
    ValueTask<bool> AddOrderAsync(Order order, CancellationToken cancellationToken);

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
