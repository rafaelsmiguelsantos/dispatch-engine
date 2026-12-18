using System.Buffers;
using Dispatch.Adapters.InMemory;
using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Domain;
using Dispatch.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

const int PositionQueueCapacity = 10_000;
const int PendingOrdersCapacity = 5_000;
TimeSpan maxTravel = TimeSpan.FromMinutes(30);

var rounds = new RoundOptions();

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
IServiceCollection services = builder.Services;

services.AddSingleton(TimeProvider.System);
services.AddSingleton(rounds);
services.AddSingleton(new PositionStoreOptions());
services.AddSingleton<IPositionStore, H3PositionStore>();
services.AddSingleton<ITravelTimeProvider>(new StraightLineTravelTimeProvider());
services.AddSingleton<IRoundListener, LoggingRoundListener>();
services.AddSingleton(new PendingOrders(PendingOrdersCapacity));
services.AddSingleton(provider => new PositionIngestion(
    provider.GetRequiredService<IPositionStore>(), PositionQueueCapacity));

// Not ArrayPool.Shared: it drops idle arrays after a full collection, and the next round would
// allocate megabytes again. A dedicated pool keeps the single buffer that rounds reuse.
services.AddSingleton(provider => new DispatchRound(
    provider.GetRequiredService<ITravelTimeProvider>(),
    provider.GetRequiredService<TimeProvider>(),
    ArrayPool<int>.Create(DispatchRound.IntBufferLength(rounds.MaxOrders, rounds.MaxCouriers), maxArraysPerBucket: 1),
    ArrayPool<long>.Create(HungarianMatcher.LongScratchLength(rounds.MaxOrders, rounds.MaxCouriers), maxArraysPerBucket: 1),
    maxTravel));
services.AddSingleton<RoundScheduler>();
services.AddHostedService<PositionIngestionWorker>();
services.AddHostedService<RoundSchedulerWorker>();

await builder.Build().RunAsync();
