using Dispatch.Application;
using Dispatch.Domain;
using Microsoft.Extensions.Logging;

namespace Dispatch.Host;

internal sealed partial class LoggingRoundListener(ILogger<LoggingRoundListener> logger) : IRoundListener
{
    public void RoundDecided(in AssignmentSummary summary, int offered) => LogDecided(
        offered, summary.AssignedOrders, summary.UnassignedOrders, summary.FoodWaitSeconds, summary.CourierWaitSeconds);

    public void RoundFailed(Exception exception) => LogFailed(exception);

    [LoggerMessage(Level = LogLevel.Information, Message =
        "Round decided: {Offered} offers from {Assigned} pairs, {Unassigned} orders left, food waits {FoodWait}s, couriers wait {CourierWait}s")]
    private partial void LogDecided(int offered, int assigned, int unassigned, long foodWait, long courierWait);

    [LoggerMessage(Level = LogLevel.Error, Message = "Round abandoned")]
    private partial void LogFailed(Exception exception);
}
