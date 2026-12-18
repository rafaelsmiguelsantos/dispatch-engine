namespace Dispatch.Domain;

public readonly record struct OrderId(long Value);

/// <summary>An order waiting for a courier.</summary>
public readonly record struct Order(OrderId Id, GeoPoint Store, DateTimeOffset FoodReadyAt);
