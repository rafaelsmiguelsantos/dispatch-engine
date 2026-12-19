using Dispatch.Application;

namespace Dispatch.Adapters.Telemetry;

/// <summary>Measures each round and passes it on.</summary>
internal sealed class MeteredRoundListener(IRoundListener inner, EngineMetrics metrics) : IRoundListener
{
    public void RoundDecided(in RoundReport report)
    {
        metrics.Add(report);
        inner.RoundDecided(report);
    }

    public void RoundFailed(Exception exception)
    {
        metrics.AddFailure();
        inner.RoundFailed(exception);
    }
}

/// <summary>Counts how many pairs were decided on real routes and how many on estimates.</summary>
internal sealed class MeteredTravelTimeListener(ITravelTimeListener inner, EngineMetrics metrics) : ITravelTimeListener
{
    public void Answered(int routed, int estimated)
    {
        metrics.AddTravelTimes(routed, estimated);
        inner.Answered(routed, estimated);
    }

    public void RoutingFailed(Exception exception)
    {
        metrics.AddRoutingFailure();
        inner.RoutingFailed(exception);
    }
}

/// <summary>
/// Counts the events that were published. Publishing is "at least once", so a repetition counts
/// twice: good enough for a rate, not for accounting.
/// </summary>
internal sealed class MeteredEventPublisher(IEventPublisher inner, EngineMetrics metrics) : IEventPublisher
{
    public async ValueTask PublishAsync(IReadOnlyList<DispatchEvent> events, CancellationToken cancellationToken)
    {
        await inner.PublishAsync(events, cancellationToken).ConfigureAwait(false);
        foreach (DispatchEvent item in events)
        {
            metrics.Add(item.Offer);
        }
    }
}
