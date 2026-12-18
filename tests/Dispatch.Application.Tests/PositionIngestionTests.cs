using Dispatch.Adapters.InMemory;
using Dispatch.Domain;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Dispatch.Application.Tests;

public sealed class PositionIngestionTests
{
    [Fact]
    public async Task Producers_wait_when_full_and_nothing_is_lost()
    {
        var clock = new FakeTimeProvider();
        var store = new H3PositionStore(clock, new PositionStoreOptions { Capacity = 10 });
        var ingestion = new PositionIngestion(store, capacity: 2);
        CancellationToken testToken = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(testToken);

        Task[] writes = [.. Enumerable.Range(1, 5).Select(id => ingestion.EnqueueAsync(Update(id), testToken).AsTask())];
        Assert.Equal(2, writes.Count(write => write.IsCompleted));
        Assert.False(ingestion.TryEnqueue(Update(6)));

        Task consumer = ingestion.RunAsync(stop.Token);
        await Task.WhenAll(writes);
        while (store.Count < 5)
        {
            await Task.Delay(1, testToken);
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consumer);

        PositionUpdate Update(int id) => new(new CourierId(id), 1, 1, new GeoPoint(0, 0), clock.GetUtcNow());
    }
}
