namespace Dispatch.Domain;

public readonly record struct OrderId(long Value);

/// <summary>An order waiting for a courier.</summary>
/// <param name="Id">Chosen by whoever sends it.</param>
/// <param name="Store">Where it is picked up.</param>
/// <param name="FoodReadyAt">When it can leave.</param>
/// <param name="Owner">Who sent it, and so who may cancel it.</param>
public readonly record struct Order(OrderId Id, GeoPoint Store, DateTimeOffset FoodReadyAt, string Owner = "");
