namespace Dispatch.Application;

/// <summary>Output port: hears how good the travel times of each round were. It decides nothing.</summary>
public interface ITravelTimeListener
{
    /// <param name="routed">Pairs whose time came from real routes.</param>
    /// <param name="estimated">Pairs that had to settle for a straight line.</param>
    void Answered(int routed, int estimated);

    /// <summary>The routing service failed or was too slow. The round goes on with estimates.</summary>
    void RoutingFailed(Exception exception);
}
