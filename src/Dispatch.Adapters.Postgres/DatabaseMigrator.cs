using System.Reflection;
using Npgsql;

namespace Dispatch.Adapters.Postgres;

/// <summary>
/// Applies the embedded scripts not applied yet, in file name order. All in one transaction: the
/// database ends up fully migrated or untouched.
/// </summary>
public sealed class DatabaseMigrator(NpgsqlDataSource dataSource)
{
    /// <summary>Returns how many scripts were applied.</summary>
    public async Task<int> MigrateAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Two processes starting together: the second waits for the lock and then finds nothing to
        // do. The key is arbitrary, it only has to be the same everywhere.
        await using (var prepare = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(7203114905);
            CREATE TABLE IF NOT EXISTS schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now());
            """,
            connection))
        {
            await prepare.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int applied = 0;
        Assembly assembly = typeof(DatabaseMigrator).Assembly;
        foreach (string name in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            await using var claim = new NpgsqlCommand(
                "INSERT INTO schema_migrations (name) VALUES ($1) ON CONFLICT DO NOTHING", connection);
            claim.Parameters.Add(new() { Value = name });
            if (await claim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                continue;
            }

            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            string script = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // the script is embedded in this assembly, not user input
            await using var command = new NpgsqlCommand(script, connection);
#pragma warning restore CA2100
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            applied++;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return applied;
    }
}
