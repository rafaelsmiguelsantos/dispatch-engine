using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>Use case: receives an order. It joins the rounds only after it is saved.</summary>
public sealed class OrderIntake(PendingOrders orders, IOfferStore store)
{
    public async ValueTask<AddOrderResult> PlaceAsync(Order order, CancellationToken cancellationToken)
    {
        // Memory first: it has the capacity limit, and refusing there costs nothing.
        AddOrderResult result = orders.TryAdd(order, heldUntil: DateTimeOffset.MaxValue);
        if (result != AddOrderResult.Added)
        {
            return result;
        }

        bool needsCourier = false;
        try
        {
            needsCourier = await store.AddOrderAsync(order, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (needsCourier)
            {
                orders.Release(order.Id);
            }
            else
            {
                orders.Remove(order.Id);
            }
        }

        return needsCourier ? AddOrderResult.Added : AddOrderResult.Duplicate;
    }
}
