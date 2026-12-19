using Dispatch.Application;
using Microsoft.Extensions.Logging;

namespace Dispatch.Host;

internal sealed partial class LoggingTravelTimeListener(ILogger<LoggingTravelTimeListener> logger) : ITravelTimeListener
{
    public void Answered(int routed, int estimated)
    {
        // Every round: the metrics count it, and the log would only get in the way.
    }

    public void RoutingFailed(Exception exception) => LogFailed(exception.Message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No routes for this round, deciding with straight lines: {Reason}")]
    private partial void LogFailed(string reason);
}
