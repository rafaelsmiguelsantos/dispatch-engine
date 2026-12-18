namespace Dispatch.Domain;

/// <summary>A position in decimal degrees. The engine never interprets it, only travel-time providers do.</summary>
public readonly record struct GeoPoint(double Latitude, double Longitude);
