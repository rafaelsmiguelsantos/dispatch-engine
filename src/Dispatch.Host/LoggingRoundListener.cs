using Dispatch.Application;
using Microsoft.Extensions.Logging;

namespace Dispatch.Host;

internal sealed partial class LoggingRoundListener(ILogger<LoggingRoundListener> logger) : IRoundListener
{
    public void RoundDecided(in RoundReport report) => LogDecided(
        report.Offered,
        report.Summary.AssignedOrders,
        report.Summary.UnassignedOrders,
        report.Summary.FoodWaitSeconds,
        report.Summary.CourierWaitSeconds,
        report.Duration.TotalMilliseconds);

    public void RoundFailed(Exception exception) => LogFailed(exception);

    [LoggerMessage(Level = LogLevel.Information, Message =
        "Round decided: {Offered} offers from {Assigned} pairs, {Unassigned} orders left, food waits {FoodWait}s, couriers wait {CourierWait}s, took {Duration:F1} ms")]
    private partial void LogDecided(int offered, int assigned, int unassigned, long foodWait, long courierWait, double duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Round abandoned")]
    private partial void LogFailed(Exception exception);
}
