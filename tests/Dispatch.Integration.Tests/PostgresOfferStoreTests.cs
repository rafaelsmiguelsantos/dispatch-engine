using Dispatch.Adapters.Postgres;
using Dispatch.Application;
using Dispatch.Domain;
using Dispatch.Tests.Contracts;
using Dispatch.Tests.Shared;
using Npgsql;
using Xunit;

namespace Dispatch.Integration.Tests;

public sealed class PostgresOfferStoreTests(PostgresFixture database)
    : OfferStoreContract, IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private PostgresOfferStore? _store;

    protected override IOfferStore Store => _store!;

    protected override IEventLog Log => _store!;

    public async ValueTask InitializeAsync()
    {
        await database.ResetAsync();
        _store = new PostgresOfferStore(database.DataSource);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Migrations_run_once_even_when_started_together()
    {
        Assert.Equal(0, await new DatabaseMigrator(database.DataSource).MigrateAsync(Token));

        await database.ExecuteAsync("CREATE DATABASE fresh");
        await using var fresh = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(database.ConnectionString) { Database = "fresh" });
        var migrator = new DatabaseMigrator(fresh);
        int[] applied = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => migrator.MigrateAsync(Token)));
        Assert.Equal(2, applied.Sum());
    }

    [Fact]
    public async Task Change_is_undone_when_its_event_cannot_be_saved()
    {
        await AddOrdersAsync(1);
        Offer offer = await CreateAsync(1, courier: 1);
        await database.ExecuteAsync("ALTER TABLE outbox ADD CONSTRAINT refuse_accepted CHECK (status <> 1)");
        try
        {
            await Assert.ThrowsAsync<PostgresException>(() => AcceptAsync(offer).AsTask());
        }
        finally
        {
            await database.ExecuteAsync("ALTER TABLE outbox DROP CONSTRAINT refuse_accepted");
        }

        Assert.Equal(offer, Assert.Single((await Store.LoadActiveAsync(Token)).LiveOffers));
    }

    [Fact]
    public async Task Simultaneous_offers_for_the_same_order_have_a_single_winner()
    {
        for (long order = 1; order <= 20; order++)
        {
            await AddOrdersAsync(order);
            IReadOnlySet<OfferId>[] created = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(
                () => Store.CreateAsync(new[] { NewOffer(order, (order * 100) + n) }, Now, Token).AsTask(), Token)));

            Assert.Equal(1, created.Sum(ids => ids.Count));
        }
    }

    [Fact]
    public async Task Database_refuses_a_second_assignment_even_without_the_application()
    {
        await AddOrdersAsync(1, 2);
        await AcceptAsync(await CreateAsync(1, courier: 1));

        PostgresException sameOrder = await Assert.ThrowsAsync<PostgresException>(() => InsertAcceptedAsync(order: 1, courier: 2));
        PostgresException sameCourier = await Assert.ThrowsAsync<PostgresException>(() => InsertAcceptedAsync(order: 2, courier: 1));

        Assert.Equal("offers_one_per_order", sameOrder.ConstraintName);
        Assert.Equal("offers_one_per_courier", sameCourier.ConstraintName);

        Task InsertAcceptedAsync(int order, int courier) => database.ExecuteAsync(
            $"INSERT INTO offers VALUES (gen_random_uuid(), {order}, {courier}, now(), 1, 2)");
    }

    [Fact]
    public async Task Cleanup_deletes_only_what_was_published_long_ago()
    {
        await AddOrdersAsync([.. Enumerable.Range(1, 7).Select(id => (long)id)]);
        for (long id = 1; id <= 7; id++)
        {
            await CreateAsync(id, courier: id);
        }

        await Log.MarkPublishedAsync(await Log.ReadUnpublishedAsync(5, Token), Now, Token); // 6 and 7 still waiting
        var options = new EventCleanupOptions { BatchSize = 2 };
        Assert.Equal(0, await new EventCleanup(Log, new FixedClock(Now + options.Retention), options).RunOnceAsync(Token));

        var cleanup = new EventCleanup(Log, new FixedClock(Now + options.Retention + TimeSpan.FromSeconds(1)), options);
        Assert.Equal(5, await cleanup.RunOnceAsync(Token));
        Assert.Equal([6, 7], (await Log.ReadUnpublishedAsync(10, Token)).Select(item => item.Offer.Order.Value));
    }

    [Fact]
    public async Task Whole_engine_delivers_an_order_on_this_database()
    {
        await using var engine = new EngineServer(database.ConnectionString);
        await ApiTests.FullDeliveryAsync(engine);
    }

    [Fact]
    public async Task Time_finer_than_the_database_keeps_is_not_taken_for_another_order()
    {
        Order order = NewOrder(1) with { FoodReadyAt = Now.AddTicks(1_234_567) }; // PostgreSQL stops at 10 ticks

        Assert.Equal(AddOrderResult.Added, await PlaceAsync());
        Assert.Equal(AddOrderResult.Added, await PlaceAsync()); // still open, and this memory had never seen it

        // Each intake has its own memory, as after a restart.
        ValueTask<AddOrderResult> PlaceAsync() => new OrderIntake(new PendingOrders(1), Store).PlaceAsync(order, Token);
    }

    [Fact]
    public async Task Local_time_is_saved_as_the_same_instant()
    {
        var saoPaulo = new DateTimeOffset(2026, 1, 1, 20, 6, 0, TimeSpan.FromHours(-3));
        await Store.AddOrderAsync(NewOrder(1) with { FoodReadyAt = saoPaulo }, Token);

        Assert.Equal(saoPaulo, Assert.Single((await Store.LoadActiveAsync(Token)).OpenOrders).FoodReadyAt);
    }
}
