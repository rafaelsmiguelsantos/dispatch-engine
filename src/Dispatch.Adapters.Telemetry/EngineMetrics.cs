using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Adapters.Telemetry;

/// <summary>
/// The instruments of the engine. The meter comes from the factory, never from a static field: the
/// gauges below hold on to the stores they read, and a static meter would keep them alive forever.
/// The container disposes the factory, and the meter with it.
/// </summary>
public sealed class EngineMetrics
{
    public const string MeterName = "Dispatch.Engine";

    private readonly Histogram<double> _roundDuration;
    private readonly Histogram<double> _decisionDuration;
    private readonly Counter<long> _decisionAllocated;
    private readonly Counter<long> _decisionsMeasured;
    private readonly Counter<long> _roundFailures;
    private readonly Counter<long> _pairs;
    private readonly Counter<long> _foodWait;
    private readonly Counter<long> _courierWait;
    private readonly Counter<long> _offers;
    private readonly Counter<long> _travelTimes;
    private readonly Counter<long> _routingFailures;

    [SuppressMessage("Reliability", "CA2000", Justification = "The factory owns the meter and disposes it.")]
    public EngineMetrics(
        IMeterFactory factory, PendingOrders orders, IPositionStore positions, PositionIngestion ingestion, SteadyClock? clock = null)
    {
        Meter meter = factory.Create(MeterName);
        _roundDuration = Duration("dispatch.round.duration", "The whole round, saving the offers included.");
        _decisionDuration = Duration("dispatch.decision.duration", "Travel times and matching of one round.");
        _decisionAllocated = meter.CreateCounter<long>(
            "dispatch.decision.allocated", "By", "Heap bytes allocated by travel times and matching.");
        _decisionsMeasured = meter.CreateCounter<long>(
            "dispatch.decision.measured", "{round}", "Rounds whose allocation could be measured.");
        _roundFailures = meter.CreateCounter<long>("dispatch.round.failures", "{round}", "Rounds abandoned.");

        // Sums, not averages: dividing two sums gives the right average over any period.
        _pairs = meter.CreateCounter<long>("dispatch.pairs", "{pair}", "Order-courier pairs chosen.");
        _foodWait = meter.CreateCounter<long>(
            "dispatch.pairs.food_wait", "s", "How long ready food should wait for pickup, summed over the pairs.");
        _courierWait = meter.CreateCounter<long>(
            "dispatch.pairs.courier_wait", "s", "How long couriers should wait at the store, summed over the pairs.");
        _offers = meter.CreateCounter<long>("dispatch.offers", "{offer}", "Offers that reached each status.");

        _travelTimes = meter.CreateCounter<long>("dispatch.travel_times", "{pair}", "Pairs measured, by where the time came from.");
        _routingFailures = meter.CreateCounter<long>(
            "dispatch.routing.failures", "{failure}", "Rounds in which the routing service failed or was too slow.");

        if (clock is not null)
        {
            meter.CreateObservableGauge(
                "dispatch.clock.drift", () => clock.Drift.TotalSeconds, "s", "How far the system clock jumped ahead of the engine's.");
        }

        meter.CreateObservableGauge("dispatch.orders.pending", () => orders.Count, "{order}", "Orders nobody accepted yet.");
        meter.CreateObservableGauge(
            "dispatch.couriers.located", () => positions.Count, "{courier}", "Couriers with a recent position.");
        meter.CreateObservableGauge(
            "dispatch.positions.queued", () => ingestion.Pending, "{position}", "Positions received and not applied yet.");

        // The default buckets are meant for milliseconds and would put every round in the first one.
        Histogram<double> Duration(string name, string description) => meter.CreateHistogram(
            name,
            "s",
            description,
            advice: new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries = [0.0001, 0.00025, 0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1],
            });
    }

    internal void Add(in RoundReport report)
    {
        _roundDuration.Record(report.Duration.TotalSeconds);
        _decisionDuration.Record(report.DecisionDuration.TotalSeconds);
        if (report.DecisionAllocatedBytes is { } allocated)
        {
            _decisionAllocated.Add(allocated);
            _decisionsMeasured.Add(1);
        }

        _pairs.Add(report.Summary.AssignedOrders);
        _foodWait.Add(report.Summary.FoodWaitSeconds);
        _courierWait.Add(report.Summary.CourierWaitSeconds);
    }

    internal void AddFailure() => _roundFailures.Add(1);

    internal void AddTravelTimes(int routed, int estimated)
    {
        _travelTimes.Add(routed, new KeyValuePair<string, object?>("source", "routed"));
        _travelTimes.Add(estimated, new KeyValuePair<string, object?>("source", "estimated"));
    }

    internal void AddRoutingFailure() => _routingFailures.Add(1);

    internal void Add(Offer offer) => _offers.Add(1, new TagList { { "status", StatusName(offer.Status) } });

    private static string StatusName(OfferStatus status) => status switch
    {
        OfferStatus.Pending => "pending",
        OfferStatus.Accepted => "accepted",
        OfferStatus.Declined => "declined",
        OfferStatus.Expired => "expired",
        OfferStatus.Completed => "completed",
        OfferStatus.Cancelled => "cancelled",
        OfferStatus.Unconfirmed => "unconfirmed",
        _ => "unknown",
    };
}
