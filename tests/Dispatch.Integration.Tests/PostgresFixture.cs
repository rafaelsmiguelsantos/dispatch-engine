using Dispatch.Adapters.Postgres;
using DotNet.Testcontainers.Builders;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Dispatch.Integration.Tests;

/// <summary>
/// One disposable PostgreSQL for the whole class. Without Docker the tests are skipped, so the
/// project passes on any machine; in CI they fail instead, or nobody would notice.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _dataSource;
    private string? _skipReason;

    public NpgsqlDataSource DataSource => _dataSource!;

    public string ConnectionString => _container!.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new PostgreSqlBuilder("postgres:18.7-alpine").Build();
            await _container.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (DockerUnavailableException exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            _skipReason = $"Docker is not available: {exception.Message}";
            return;
        }

        _dataSource = NpgsqlDataSource.Create(ConnectionString);
        await new DatabaseMigrator(_dataSource).MigrateAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Empties the tables, or skips the test when there is no database.</summary>
    public async Task ResetAsync()
    {
        Assert.SkipWhen(_skipReason is not null, _skipReason ?? "");
        await ExecuteAsync("TRUNCATE orders, offers, outbox RESTART IDENTITY");
    }

    public async Task ExecuteAsync(string sql)
    {
#pragma warning disable CA2100 // fixed test statements
        await using NpgsqlCommand command = DataSource.CreateCommand(sql);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
