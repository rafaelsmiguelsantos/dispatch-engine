namespace Dispatch.Domain;

/// <summary>A position in decimal degrees. The engine never interprets it, only adapters do.</summary>
public readonly record struct GeoPoint(double Latitude, double Longitude)
{
    /// <summary>False for NaN too, because every comparison with NaN is false.</summary>
    public bool IsValid => Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180;
}
