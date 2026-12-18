using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>One pair chosen by a round.</summary>
public readonly record struct RoundDecision(OrderId Order, CourierId Courier);

/// <summary>Output port: hears how each round went. It observes and decides nothing.</summary>
public interface IRoundListener
{
    /// <param name="summary">What the round decided.</param>
    /// <param name="offered">Offers actually created.</param>
    void RoundDecided(in AssignmentSummary summary, int offered);

    /// <summary>The round was abandoned (budget exceeded or failure). Nothing changed; the next one retries.</summary>
    void RoundFailed(Exception exception);
}
