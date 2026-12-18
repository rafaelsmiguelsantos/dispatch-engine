using System.Buffers;
using Dispatch.Adapters.InMemory;
using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

const int PositionQueueCapacity = 10_000;
const int PendingOrdersCapacity = 5_000;
TimeSpan maxTravel = TimeSpan.FromMinutes(30);

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
IServiceCollection services = builder.Services;

services.AddSingleton(TimeProvider.System);
services.AddSingleton(new RoundOptions());
services.AddSingleton(new PositionStoreOptions());
services.AddSingleton<IPositionStore, H3PositionStore>();
services.AddSingleton<ITravelTimeProvider>(new StraightLineTravelTimeProvider());
services.AddSingleton<IRoundListener, LoggingRoundListener>();
services.AddSingleton(new PendingOrders(PendingOrdersCapacity));
services.AddSingleton(provider => new PositionIngestion(
    provider.GetRequiredService<IPositionStore>(), PositionQueueCapacity));
services.AddSingleton(provider => new DispatchRound(
    provider.GetRequiredService<ITravelTimeProvider>(),
    provider.GetRequiredService<TimeProvider>(),
    ArrayPool<int>.Shared,
    ArrayPool<long>.Shared,
    maxTravel));
services.AddSingleton<RoundScheduler>();
services.AddHostedService<PositionIngestionWorker>();
services.AddHostedService<RoundSchedulerWorker>();

await builder.Build().RunAsync();
