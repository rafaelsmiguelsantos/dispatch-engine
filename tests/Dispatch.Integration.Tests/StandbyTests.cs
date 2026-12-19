using Dispatch.Adapters.Api;
using Dispatch.Adapters.Postgres;
using Npgsql;
using Xunit;

namespace Dispatch.Integration.Tests;

/// <summary>Two engines on one database: one works, the other waits.</summary>
public sealed class StandbyTests(PostgresFixture database) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await database.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Standby_takes_over_with_the_commitments_of_the_one_that_left()
    {
        var active = new EngineServer(database.ConnectionString);
        Task<EngineServer> waiting;
        CourierOfferResponse offer;
        try
        {
            await active.PlaceAsync(10, EngineServer.NewOrder());
            await active.PlaceAsync(11, EngineServer.NewOrder());
            await active.ReportAsync(EngineServer.Reading(courier: 1));
            offer = await active.WaitForOfferAsync(1);

            waiting = Task.Run(() => new EngineServer(database.ConnectionString), Token);
            await Task.Delay(1500, Token);
            Assert.False(waiting.IsCompleted); // it does not even listen
        }
        finally
        {
            await active.DisposeAsync();
        }

        await using EngineServer standby = await waiting.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal("Accepted", (await standby.AnswerAsync(offer.Offer.Id, "accept", courier: 1)).Offer!.Status.ToString());
        await standby.ReportAsync(EngineServer.Reading(courier: 2));
        Assert.Equal(21 - offer.Offer.OrderId, (await standby.WaitForOfferAsync(2)).Offer.OrderId);
    }

    [Fact]
    public async Task Connection_killed_by_the_server_is_recovered_when_nobody_took_over()
    {
        await using var engineLock = new EngineLock(database.DataSource, TimeProvider.System);
        await engineLock.AcquireAsync(_ => Assert.Fail("nobody else is here"), Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task holding = engineLock.HoldAsync(stop.Token);

        await KillHolderAsync();
        while (await CountAsync("granted") == 0)
        {
            await Task.Delay(100, Token);
        }

        Assert.False(holding.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => holding);
    }

    [Fact]
    public async Task Engine_that_was_replaced_finds_out_and_stops()
    {
        await using var first = new EngineLock(database.DataSource, TimeProvider.System);
        await first.AcquireAsync(_ => { }, Token);
        Task holding = first.HoldAsync(Token);

        bool waited = false;
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var second = new EngineLock(database.DataSource, TimeProvider.System);
        Task acquiring = second.AcquireAsync(
            reason =>
            {
                waited = reason is null;
                giveUp.Cancel();
            },
            giveUp.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring);
        Assert.True(waited);

        // Somebody already in the queue of the server: when the first one falls, nobody else can win.
        await using NpgsqlConnection successor = await database.DataSource.OpenConnectionAsync(Token);
        await using var take = new NpgsqlCommand(
            """
            SELECT pg_advisory_lock((classid::bigint << 32) | objid::bigint)
            FROM pg_locks WHERE locktype = 'advisory' AND granted
            """,
            successor);
        Task taking = take.ExecuteNonQueryAsync(Token);
        while (await CountAsync("NOT granted") == 0)
        {
            await Task.Delay(50, Token);
        }

        await KillHolderAsync();
        await taking;

        await holding.WaitAsync(TimeSpan.FromSeconds(40), Token);
        Assert.Equal(1, await CountAsync("granted"));
    }

    [Fact]
    public async Task Unreachable_database_is_reported_once_and_not_taken_for_another_engine()
    {
        await using NpgsqlDataSource nowhere = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Username=x;Timeout=1");
        await using var engineLock = new EngineLock(nowhere, TimeProvider.System);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        List<Exception?> reasons = [];
        Task acquiring = engineLock.AcquireAsync(reasons.Add, stop.Token);

        await Task.WhenAny(acquiring, Task.Delay(2500, Token));
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring);
        Assert.IsType<NpgsqlException>(Assert.Single(reasons));
    }

    private Task KillHolderAsync() => database.ExecuteAsync(
        "SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype = 'advisory' AND granted");

    private async Task<long> CountAsync(string state)
    {
        await using NpgsqlCommand command = database.DataSource.CreateCommand(
            $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND {state}");
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }
}
