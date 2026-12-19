using System.ComponentModel.DataAnnotations;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Adapters.Api;

// The public contract, separate from the domain so that each can change without breaking the other.
// The attributes go on the properties because the OpenAPI document only looks there.

public sealed record Position([property: Range(-90.0, 90.0)] double Latitude, [property: Range(-180.0, 180.0)] double Longitude);

public sealed record OrderRequest(Position Store, DateTimeOffset FoodReadyAt);

public sealed record OrderResponse(long Id, Position Store, DateTimeOffset FoodReadyAt);

/// <param name="Version">The version of the offer the courier saw.</param>
public sealed record AnswerRequest(int Version);

/// <param name="Id">Identifies the offer.</param>
/// <param name="OrderId">What has to be delivered.</param>
/// <param name="CourierId">Who was asked.</param>
/// <param name="Status">Where it is in its life cycle.</param>
/// <param name="Version">To be sent back with the answer.</param>
/// <param name="ExpiresAt">Deadline to answer while pending, and to deliver once accepted.</param>
public sealed record OfferResponse(
    Guid Id, long OrderId, long CourierId, OfferStatus Status, int Version, DateTimeOffset ExpiresAt)
{
    internal static OfferResponse From(Offer offer) => new(
        offer.Id.Value, offer.Order.Value, offer.Courier.Value, offer.Status, offer.Version, offer.ExpiresAt);
}

public sealed record CourierOfferResponse(OfferResponse Offer, Position Store, DateTimeOffset FoodReadyAt);

public sealed record ComparedOrder([property: StringLength(100)] string Name, [property: Range(-1440.0, 1440.0)] double ReadyInMinutes);

/// <param name="Couriers">Names, in the order of the matrix columns.</param>
/// <param name="Orders">Orders, in arrival order and in the order of the matrix rows.</param>
/// <param name="TravelMinutes">One row per order, one column per courier.</param>
public sealed record ComparisonRequest(
    [property: MinLength(1), MaxLength(100)] string[] Couriers,
    [property: MinLength(1), MaxLength(100)] ComparedOrder[] Orders,
    double[][] TravelMinutes) : IValidatableObject
{
    private const double MaxMinutes = 1440;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // The nullability of the elements of an array is not checked by the serializer.
        if (Array.Exists(Orders, order => order is null) || Array.Exists(Couriers, courier => courier is null))
        {
            yield return new ValidationResult("Orders and couriers cannot be null.", [nameof(Orders), nameof(Couriers)]);
        }
        else if (TravelMinutes.Length != Orders.Length
            || Array.Exists(TravelMinutes, row => row is null || row.Length != Couriers.Length))
        {
            yield return new ValidationResult(
                "There must be one row per order and one column per courier.", [nameof(TravelMinutes)]);
        }
        else if (Array.Exists(TravelMinutes, row => Array.Exists(row, minutes => minutes is not (>= 0 and <= MaxMinutes))))
        {
            yield return new ValidationResult(
                $"Travel times must be between 0 and {MaxMinutes} minutes.", [nameof(TravelMinutes)]);
        }
    }
}

public sealed record ComparisonResponse(
    DispatchPolicy Policy,
    IReadOnlyList<AssignmentResponse> Assignments,
    double FoodWaitMinutes,
    double CourierWaitMinutes);

/// <param name="Order">Name of the order.</param>
/// <param name="Courier">Name of the courier, or null if nobody was left.</param>
public sealed record AssignmentResponse(string Order, string? Courier);
