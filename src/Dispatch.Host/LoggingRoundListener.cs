using Dispatch.Application;
using Dispatch.Domain;
using Microsoft.Extensions.Logging;

namespace Dispatch.Host;

/// <summary>Logs decisions. Milestone 3 replaces it with the offer life cycle.</summary>
internal sealed partial class LoggingRoundListener(ILogger<LoggingRoundListener> logger) : IRoundListener
{
    public ValueTask RoundDecidedAsync(
        ReadOnlyMemory<RoundDecision> decisions, AssignmentSummary summary, CancellationToken cancellationToken)
    {
        LogDecided(summary.AssignedOrders, summary.UnassignedOrders, summary.FoodWaitSeconds, summary.CourierWaitSeconds);
        return ValueTask.CompletedTask;
    }

    public void RoundFailed(Exception exception) => LogFailed(exception);

    [LoggerMessage(Level = LogLevel.Information, Message =
        "Round decided: {Assigned} assigned, {Unassigned} left, food waits {FoodWait}s, couriers wait {CourierWait}s")]
    private partial void LogDecided(int assigned, int unassigned, long foodWait, long courierWait);

    [LoggerMessage(Level = LogLevel.Error, Message = "Round abandoned")]
    private partial void LogFailed(Exception exception);
}
