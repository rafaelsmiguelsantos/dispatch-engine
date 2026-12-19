using Npgsql;

namespace Dispatch.Adapters.Postgres;

/// <summary>
/// Lets one engine at a time work on a database; the others wait for their turn. It is an advisory lock
/// held by a connection of its own: when the process dies the connection goes with it, and PostgreSQL
/// hands the lock to the next one. A lease with an expiry date would do the same, but would depend on
/// the clocks.
/// </summary>
/// <remarks>
/// This avoids wasted work; it is not what keeps the data right. For a few seconds two engines can
/// believe it is their turn, and then the unique indexes decide.
/// </remarks>
public sealed class EngineLock(NpgsqlDataSource dataSource, TimeProvider clock) : IAsyncDisposable
{
    private const long Key = 7203114906; // arbitrary, next to the one used by the migrations

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Longer than the server takes to notice a dead holder (see TryAcquireAsync), because that dead
    /// holder may be our own previous connection.
    /// </summary>
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(15);

    private NpgsqlConnection? _connection;
    private NpgsqlException? _unreachable;

    /// <summary>Waits for the turn. An unreachable database is just a longer wait.</summary>
    /// <param name="onWaiting">
    /// Called when the wait starts and whenever its reason changes: null when somebody else has the lock,
    /// or why the database did not answer.
    /// </param>
    /// <param name="cancellationToken">Gives up waiting.</param>
    public async Task AcquireAsync(Action<Exception?> onWaiting, CancellationToken cancellationToken)
    {
        (bool Waiting, string? Reason) told = default;
        while (await TryAcquireAsync(cancellationToken).ConfigureAwait(false) is var acquired && acquired != true)
        {
            Exception? reason = acquired is null ? _unreachable : null;
            if (told != (true, reason?.Message))
            {
                onWaiting(reason);
                told = (true, reason?.Message);
            }

            await Task.Delay(RetryInterval, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Keeps the lock. Returns when another engine has it, and then this one has to stop: its memory no
    /// longer tells the truth. While the database is unreachable it keeps trying, because nobody else can
    /// take over either.
    /// </summary>
    public async Task HoldAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(HeartbeatInterval, clock, cancellationToken).ConfigureAwait(false);
            if (!await IsAliveAsync(cancellationToken).ConfigureAwait(false)
                && !await RecoverAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not { } connection)
        {
            return;
        }

        _connection = null;
        try
        {
            // Closing would only return the connection to the pool, with the lock.
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock_all()", connection);
            await release.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            // The connection was already gone, and the lock with it.
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<bool> RecoverAsync(CancellationToken cancellationToken)
    {
        await DisposeAsync().ConfigureAwait(false);
        long? refusedSince = null;
        while (true)
        {
            switch (await TryAcquireAsync(cancellationToken).ConfigureAwait(false))
            {
                case true:
                    return true;
                case null:
                    refusedSince = null;
                    break;
                case false:
                    refusedSince ??= clock.GetTimestamp();
                    if (clock.GetElapsedTime(refusedSince.Value) >= GiveUpAfter)
                    {
                        return false;
                    }

                    break;
            }

            await Task.Delay(RetryInterval, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>True if it got the lock, false if someone has it, null if the database did not answer.</summary>
    private async Task<bool?> TryAcquireAsync(CancellationToken cancellationToken)
    {
        NpgsqlConnection? connection = null;
        try
        {
            connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            // If this machine loses power nobody closes the connection, and the server could take hours
            // to notice. With the timeout it ends the session after 10 s without a heartbeat.
            await using var command = new NpgsqlCommand(
                "SET idle_session_timeout = '10s'; SELECT pg_try_advisory_lock(@key)", connection)
            { CommandTimeout = 5 };
            command.Parameters.AddWithValue("key", Key);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                _connection = connection;
                connection = null;
                return true;
            }

            return false;
        }
        catch (NpgsqlException exception)
        {
            _unreachable = exception;
            return null;
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> IsAliveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new NpgsqlCommand("SELECT 1", _connection) { CommandTimeout = 5 };
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            return false;
        }
    }
}
