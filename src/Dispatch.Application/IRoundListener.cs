using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>One pair chosen by a round.</summary>
public readonly record struct RoundDecision(OrderId Order, CourierId Courier);

/// <summary>Output port: receives what each round decided.</summary>
public interface IRoundListener
{
    /// <summary>
    /// Takes over the decisions. If it throws, the orders stay pending and the couriers stay free.
    /// The memory belongs to the scheduler and is reused as soon as the returned task completes.
    /// </summary>
    ValueTask RoundDecidedAsync(
        ReadOnlyMemory<RoundDecision> decisions, AssignmentSummary summary, CancellationToken cancellationToken);

    /// <summary>The round was abandoned (budget exceeded or failure). Nothing changed; the next one retries.</summary>
    void RoundFailed(Exception exception);
}
