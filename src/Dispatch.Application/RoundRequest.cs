using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>
/// Snapshot of one round as parallel arrays: entry i of <see cref="Stores"/> and
/// <see cref="FoodReadyAt"/> describe the same order. Orders come in arrival order.
/// </summary>
public readonly record struct RoundRequest(
    ReadOnlyMemory<GeoPoint> Stores,
    ReadOnlyMemory<DateTimeOffset> FoodReadyAt,
    ReadOnlyMemory<GeoPoint> Couriers);
