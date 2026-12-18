using Dispatch.Domain;

namespace Dispatch.Adapters.TravelTime;

internal static class TravelSeconds
{
    /// <summary>Rounds up, so an estimate never promises an arrival earlier than computed.</summary>
    public static int From(double seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seconds);
        return seconds < CostMatrix.Infeasible ? (int)Math.Ceiling(seconds) : CostMatrix.Infeasible;
    }
}
