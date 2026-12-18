using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>
/// Snapshot of one round as parallel arrays: entry i of <see cref="Stores"/> and
/// <see cref="FoodReadyAt"/> describe the same order. Orders come in arrival order.
/// </summary>
/// <param name="Stores">Where each order is picked up.</param>
/// <param name="FoodReadyAt">When each order is ready.</param>
/// <param name="Couriers">Position of each free courier.</param>
/// <param name="BlockedCells">Matrix positions (order * couriers + courier) that must not be chosen.</param>
public readonly record struct RoundRequest(
    ReadOnlyMemory<GeoPoint> Stores,
    ReadOnlyMemory<DateTimeOffset> FoodReadyAt,
    ReadOnlyMemory<GeoPoint> Couriers,
    ReadOnlyMemory<int> BlockedCells = default);
