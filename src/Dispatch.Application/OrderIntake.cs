using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>
/// Use case: receives an order. It joins the rounds only after it is saved. The order id is the
/// idempotency key: sending the same order again is safe, and reusing its id for another is refused.
/// </summary>
public sealed class OrderIntake(PendingOrders orders, IOfferStore store)
{
    public async ValueTask<AddOrderResult> PlaceAsync(Order order, CancellationToken cancellationToken)
    {
        order = order with { FoodReadyAt = order.FoodReadyAt.ToWholeMilliseconds() };

        // Memory first: it has the capacity limit, and refusing there costs nothing.
        AddOrderResult result = orders.TryAdd(order, heldUntil: PendingOrders.Unsaved);
        if (result != AddOrderResult.Added)
        {
            return result;
        }

        bool joinsRounds = false;
        try
        {
            SavedOrder saved = await store.AddOrderAsync(order, cancellationToken).ConfigureAwait(false);
            if (saved.Order != order)
            {
                return AddOrderResult.Conflict;
            }

            if (saved.Cancelled)
            {
                return AddOrderResult.Cancelled;
            }

            joinsRounds = saved.NeedsCourier;
            return saved.NeedsCourier ? AddOrderResult.Added : AddOrderResult.Duplicate;
        }
        finally
        {
            if (joinsRounds)
            {
                orders.Release(order.Id);
            }
            else
            {
                orders.Remove(order.Id);
            }
        }
    }
}
