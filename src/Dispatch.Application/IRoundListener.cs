using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>One pair chosen by a round.</summary>
public readonly record struct RoundDecision(OrderId Order, CourierId Courier);

/// <summary>How one round went.</summary>
/// <param name="Summary">What the round decided.</param>
/// <param name="Offered">Offers actually created.</param>
/// <param name="Duration">The whole round, saving the offers included.</param>
/// <param name="DecisionDuration">Travel times and matching only.</param>
/// <param name="DecisionAllocatedBytes">
/// Heap bytes the decision allocated, or null when it waited for travel times: the runtime counts per
/// thread, and after a wait the work may go on in another one.
/// </param>
public readonly record struct RoundReport(
    AssignmentSummary Summary,
    int Offered,
    TimeSpan Duration,
    TimeSpan DecisionDuration,
    long? DecisionAllocatedBytes);

/// <summary>Output port: hears how each round went. It observes and decides nothing.</summary>
public interface IRoundListener
{
    /// <summary>Only rounds that chose at least one pair are reported.</summary>
    void RoundDecided(in RoundReport report);

    /// <summary>The round was abandoned (budget exceeded or failure). Nothing changed; the next one retries.</summary>
    void RoundFailed(Exception exception);
}
