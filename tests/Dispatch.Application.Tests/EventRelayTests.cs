using Dispatch.Domain;
using Dispatch.Tests.Shared;
using Xunit;

namespace Dispatch.Application.Tests;

public sealed class EventRelayTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Publishes_everything_in_order_across_batches()
    {
        var log = new FakeLog(events: 25);
        var publisher = new RecordingPublisher();
        var relay = new EventRelay(log, publisher, new FixedClock(Now), batchSize: 10);

        Assert.Equal(25, await relay.RunOnceAsync(Token));
        Assert.Equal(Enumerable.Range(1, 25).Select(id => (long)id), publisher.Ids);
        Assert.Equal(0, await relay.RunOnceAsync(Token));
    }

    [Fact]
    public async Task Failure_after_publishing_repeats_events_instead_of_losing_them()
    {
        var log = new FakeLog(events: 2) { FailNextMark = true };
        var publisher = new RecordingPublisher();
        var relay = new EventRelay(log, publisher, new FixedClock(Now));

        await Assert.ThrowsAsync<InvalidOperationException>(() => relay.RunOnceAsync(Token).AsTask());
        await relay.RunOnceAsync(Token);

        Assert.Equal([1, 2, 1, 2], publisher.Ids);
    }

    private sealed class FakeLog(int events) : IEventLog
    {
        public ValueTask<int> DeletePublishedAsync(DateTimeOffset before, int max, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        private readonly List<DispatchEvent> _waiting =
            [.. Enumerable.Range(1, events).Select(id => new DispatchEvent(id, default(Offer), Now))];

        public bool FailNextMark { get; set; }

        public ValueTask<IReadOnlyList<DispatchEvent>> ReadUnpublishedAsync(int max, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<DispatchEvent>>([.. _waiting.Take(max)]);

        public ValueTask MarkPublishedAsync(
            IReadOnlyList<DispatchEvent> events, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (FailNextMark)
            {
                FailNextMark = false;
                throw new InvalidOperationException("Crash.");
            }

            _waiting.RemoveAll(events.Contains);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingPublisher : IEventPublisher
    {
        public List<long> Ids { get; } = [];

        public ValueTask PublishAsync(IReadOnlyList<DispatchEvent> events, CancellationToken cancellationToken)
        {
            Ids.AddRange(events.Select(item => item.Id));
            return ValueTask.CompletedTask;
        }
    }
}
