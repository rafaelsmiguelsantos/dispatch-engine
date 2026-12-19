using System.Buffers;
using Dispatch.Adapters.Api;
using Dispatch.Adapters.InMemory;
using Dispatch.Adapters.JsonLines;
using Dispatch.Adapters.Postgres;
using Dispatch.Adapters.Telemetry;
using Dispatch.Adapters.TravelTime;
using Dispatch.Application;
using Dispatch.Domain;
using Npgsql;

namespace Dispatch.Host;

/// <summary>Puts the engine together. Outside Program so that a test can start exactly what production starts.</summary>
internal static partial class EngineHost
{
    public static WebApplication Create(string[] args, Action<IServiceCollection>? configure = null)
    {
        const int PositionQueueCapacity = 10_000;
        const int PendingOrdersCapacity = 5_000;
        TimeSpan maxTravel = TimeSpan.FromMinutes(30);

        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        IServiceCollection services = builder.Services;
        string? connectionString = builder.Configuration.GetConnectionString("Dispatch");
        bool hasDatabase = !string.IsNullOrEmpty(connectionString);

        // Only with a database is there something to come back to after a restart.
        var rounds = new RoundOptions { WarmUp = hasDatabase ? TimeSpan.FromSeconds(5) : TimeSpan.Zero };
        var offers = new OfferOptions();
        offers = offers with { MaxDelivery = builder.Configuration.GetValue("Offers:MaxDelivery", offers.MaxDelivery) };

        services.AddSingleton(new SteadyClock(TimeProvider.System));
        services.AddSingleton<TimeProvider>(provider => provider.GetRequiredService<SteadyClock>());
        services.AddSingleton(rounds);
        services.AddSingleton(offers);
        services.AddSingleton(new PositionStoreOptions());
        services.AddSingleton<H3PositionStore>();
        services.AddSingleton<LoggingTravelTimeListener>();
        AddTravelTimes(services, builder.Configuration["Routing:Url"]);
        services.AddSingleton<LoggingRoundListener>();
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
        services.AddSingleton(provider => new BlockedPairs(
            provider.GetRequiredService<TimeProvider>(), offers.RefusalCooldown, rounds.MaxBlockedPairs));
        services.AddSingleton<OrderIntake>();
        services.AddSingleton<OfferService>();
        services.AddSingleton<RoundScheduler>();
        services.AddSingleton<PolicyComparison>();
        services.AddSingleton(new EventCleanupOptions
        {
            Retention = builder.Configuration.GetValue("Events:Retention", new EventCleanupOptions().Retention),
        });
        services.AddSingleton<EventCleanup>();
        services.AddSingleton(provider => new EventRelay(
            provider.GetRequiredService<IEventLog>(),
            provider.GetRequiredService<IEventPublisher>(),
            provider.GetRequiredService<TimeProvider>()));

        // Memory by default; PostgreSQL when there is a connection string (ConnectionStrings__Dispatch).
        if (hasDatabase)
        {
            services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString!)); // the container disposes it
            services.AddSingleton<EngineLock>();
            services.AddHostedService<Turn>(); // first: nobody touches the tables before their turn
            services.AddSingleton<DatabaseMigrator>();
            services.AddHostedService<DatabaseMigration>();
            AddOfferStore<PostgresOfferStore>(services);
            services.AddHostedService<EventCleanupWorker>();
        }
        else
        {
            services.AddSingleton(new OfferStoreLimits());
            AddOfferStore<InMemoryOfferStore>(services);
        }

        // Events go to the log by default; to a file when there is a path (Events__File).
        if (builder.Configuration["Events:File"] is { Length: > 0 } eventsFile)
        {
            var rotation = new FileRotation();
            rotation = new FileRotation(
                builder.Configuration.GetValue("Events:MaxFileBytes", rotation.MaxFileBytes),
                builder.Configuration.GetValue("Events:MaxFiles", rotation.MaxFiles));
            services.AddSingleton(_ => new JsonLinesEventPublisher(eventsFile, rotation));
            services.AddDispatchTelemetry<H3PositionStore, LoggingRoundListener, LoggingTravelTimeListener, JsonLinesEventPublisher>(builder.Configuration);
        }
        else
        {
            services.AddSingleton<LoggingEventPublisher>();
            services.AddDispatchTelemetry<H3PositionStore, LoggingRoundListener, LoggingTravelTimeListener, LoggingEventPublisher>(builder.Configuration);
        }

        services.AddHostedService<StateRecovery>();
        services.AddHostedService<PositionIngestionWorker>();
        services.AddHostedService<RoundSchedulerWorker>();
        services.AddHostedService<OfferExpiryWorker>();
        services.AddHostedService<EventRelayWorker>();
        services.AddHostedService<ClockWatcher>();

        services.AddDispatchApi();

        configure?.Invoke(services); // last, so it can replace anything above

        WebApplication app = builder.Build();
        app.UseDispatchApi();
        if (!hasDatabase)
        {
            LogInMemory(app.Logger);
        }

        return app;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "No database configured: orders and offers live in memory and are lost when the engine stops")]
    private static partial void LogInMemory(ILogger logger);

    // Straight lines by default; real streets when there is an OSRM server (Routing__Url).
    private static void AddTravelTimes(IServiceCollection services, string? routingUrl)
    {
        var estimates = new StraightLineTravelTimeProvider();
        if (string.IsNullOrEmpty(routingUrl))
        {
            services.AddSingleton<ITravelTimeProvider>(estimates);
            return;
        }

        const string Client = "routing";
        services
            .AddHttpClient(Client, client => client.BaseAddress = new Uri(routingUrl.TrimEnd('/') + "/"))
            .RemoveAllLoggers(); // the address has the couriers' positions, and there is one per round
        services.AddSingleton<ITravelTimeProvider>(provider => new OsrmTravelTimeProvider(
            () => provider.GetRequiredService<IHttpClientFactory>().CreateClient(Client),
            estimates,
            provider.GetRequiredService<ITravelTimeListener>(),
            provider.GetRequiredService<TimeProvider>(),
            new RoutingOptions()));
    }

    // One instance behind both ports: the offers and their events share the same transaction.
    private static void AddOfferStore<T>(IServiceCollection services)
        where T : class, IOfferStore, IEventLog
    {
        services.AddSingleton<T>();
        services.AddSingleton<IOfferStore>(provider => provider.GetRequiredService<T>());
        services.AddSingleton<IEventLog>(provider => provider.GetRequiredService<T>());
    }
}
