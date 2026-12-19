using System.Diagnostics.Metrics;
using Dispatch.Adapters.InMemory;
using Dispatch.Adapters.Telemetry;
using Dispatch.Application;
using Dispatch.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dispatch.Adapters.Tests;

public sealed class TelemetryTests : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly MeterListener _collector = new();
    private readonly Dictionary<string, double> _totals = [];
    private readonly FakeSink _sink = new();

    public TelemetryTests()
    {
        _services = new ServiceCollection()
            .AddMetrics()
            .AddSingleton(_sink)
            .AddSingleton(new PendingOrders(capacity: 10))
            .AddSingleton(new H3PositionStore(TimeProvider.System, new PositionStoreOptions { Capacity = 10 }))
            .AddSingleton(provider => new PositionIngestion(provider.GetRequiredService<IPositionStore>(), capacity: 10))
            .AddDispatchTelemetry<H3PositionStore, FakeSink, FakeSink, FakeSink>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        IMeterFactory factory = _services.GetRequiredService<IMeterFactory>();

        // Only the meter of this test: others run in parallel in the same process.
        _collector.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == EngineMetrics.MeterName && instrument.Meter.Scope == factory)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _collector.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, value, tags));
        _collector.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        _collector.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        _collector.Start();
    }

    public void Dispose()
    {
        _collector.Dispose();
        _services.Dispose();
    }

    [Fact]
    public void Rounds_are_measured_and_still_reach_the_listener()
    {
        IRoundListener listener = _services.GetRequiredService<IRoundListener>();
        var summary = new AssignmentSummary(AssignedOrders: 3, UnassignedOrders: 2, FoodWaitSeconds: 90, CourierWaitSeconds: 30);
        listener.RoundDecided(new RoundReport(summary, 3, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(0.25), 64));
        listener.RoundDecided(new RoundReport(summary, 3, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(0.25), null));
        listener.RoundFailed(new TimeoutException());

        Assert.Equal((2, 1), (_sink.Rounds, _sink.Failures));
        Assert.Equal(1, _totals["dispatch.round.duration"]);
        Assert.Equal(0.5, _totals["dispatch.decision.duration"]);
        Assert.Equal((64, 1), (_totals["dispatch.decision.allocated"], _totals["dispatch.decision.measured"]));
        Assert.Equal((6, 180, 60), (_totals["dispatch.pairs"], _totals["dispatch.pairs.food_wait"], _totals["dispatch.pairs.courier_wait"]));
        Assert.Equal(1, _totals["dispatch.round.failures"]);
    }

    [Fact]
    public void Travel_times_are_counted_by_source_and_still_reach_the_listener()
    {
        ITravelTimeListener listener = _services.GetRequiredService<ITravelTimeListener>();
        listener.Answered(routed: 5, estimated: 2);
        listener.RoutingFailed(new TimeoutException());

        Assert.Equal((5, 2, 1), _sink.Travel);
        Assert.Equal(5, _totals["dispatch.travel_times routed"]);
        Assert.Equal(2, _totals["dispatch.travel_times estimated"]);
        Assert.Equal(1, _totals["dispatch.routing.failures"]);
    }

    [Fact]
    public async Task Offers_are_counted_by_status_once_published()
    {
        IEventPublisher publisher = _services.GetRequiredService<IEventPublisher>();
        DispatchEvent[] events = [NewEvent(OfferStatus.Pending), NewEvent(OfferStatus.Pending), NewEvent(OfferStatus.Accepted)];
        await publisher.PublishAsync(events, TestContext.Current.CancellationToken);

        Assert.Equal(3, _sink.Published);
        Assert.Equal((2, 1), (_totals["dispatch.offers pending"], _totals["dispatch.offers accepted"]));

        _sink.Broken = true;
        await Assert.ThrowsAsync<IOException>(async () => await publisher.PublishAsync(events, TestContext.Current.CancellationToken));
        Assert.Equal(2, _totals["dispatch.offers pending"]);
    }

    [Fact]
    public void Gauges_read_the_current_state()
    {
        _services.GetRequiredService<EngineMetrics>();
        _services.GetRequiredService<PendingOrders>().TryAdd(new Order(new OrderId(1), default, default));
        PositionUpdate update = new(new CourierId(1), 1, 1, default, DateTimeOffset.UtcNow);
        _services.GetRequiredService<IPositionStore>().Apply(update);
        Assert.True(_services.GetRequiredService<PositionIngestion>().TryEnqueue(update));
        Assert.True(_services.GetRequiredService<PositionIngestion>().TryEnqueue(update));

        _collector.RecordObservableInstruments();

        Assert.Equal(
            (1, 1, 2),
            (_totals["dispatch.orders.pending"], _totals["dispatch.couriers.located"], _totals["dispatch.positions.queued"]));
    }

    [Fact]
    public void Positions_are_counted_by_what_became_of_them()
    {
        IPositionStore positions = _services.GetRequiredService<IPositionStore>();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var update = new PositionUpdate(new CourierId(1), 1, 1, default, now);
        positions.Apply(update);
        positions.Apply(update);
        positions.Apply(update with { Sequence = 2, MeasuredAt = now.AddMinutes(1) });

        Assert.Equal((1, 1, 1), (
            _totals["dispatch.positions accepted"],
            _totals["dispatch.positions stale"],
            _totals["dispatch.positions outside_validity"]));
    }

    private static DispatchEvent NewEvent(OfferStatus status) =>
        new(1, new Offer(new OfferId(Guid.NewGuid()), new OrderId(1), new CourierId(1), default, status), default);

    private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        string key = tags.IsEmpty ? instrument.Name : $"{instrument.Name} {tags[0].Value}";
        _totals[key] = _totals.GetValueOrDefault(key) + value;
    }

    private sealed class FakeSink : IRoundListener, ITravelTimeListener, IEventPublisher
    {
        public (int Routed, int Estimated, int Failures) Travel { get; private set; }

        public void Answered(int routed, int estimated) =>
            Travel = (Travel.Routed + routed, Travel.Estimated + estimated, Travel.Failures);

        public void RoutingFailed(Exception exception) => Travel = Travel with { Failures = Travel.Failures + 1 };

        public bool Broken { get; set; }

        public int Rounds { get; private set; }

        public int Failures { get; private set; }

        public int Published { get; private set; }

        public void RoundDecided(in RoundReport report) => Rounds++;

        public void RoundFailed(Exception exception) => Failures++;

        public ValueTask PublishAsync(IReadOnlyList<DispatchEvent> events, CancellationToken cancellationToken)
        {
            if (Broken)
            {
                throw new IOException();
            }

            Published += events.Count;
            return ValueTask.CompletedTask;
        }
    }
}
