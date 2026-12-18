namespace Dispatch.Domain;

/// <summary>
/// What happens at the store counter for one courier-order pair. All values are whole seconds
/// relative to the start of the round, so a negative food-ready time means "already waiting".
/// </summary>
public readonly record struct Pickup(long DepartureSeconds, long FoodWaitSeconds, long CourierWaitSeconds)
{
    /// <summary>The order leaves when the food is ready AND the courier is there: whichever is last.</summary>
    public static Pickup At(int courierArrivalSeconds, int foodReadySeconds)
    {
        // long: the difference of two ints may not fit in an int.
        long departure = Math.Max(courierArrivalSeconds, foodReadySeconds);
        return new Pickup(departure, departure - foodReadySeconds, departure - courierArrivalSeconds);
    }
}
